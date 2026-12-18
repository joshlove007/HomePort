using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.QBittorrent;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.QBittorrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class QBittorrentWidgetTests : IDisposable
{
    private const string QueuePath = "/api/v2/homepage/qbittorrent/queue";
    private const string DataPath = "/homepage/data/qbittorrent";

    private readonly FakeQBittorrent _qbt = new();
    private readonly HomePortFactory _factory;

    public QBittorrentWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(QBittorrentSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _qbt);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _qbt.Dispose();
    }

    private static QBittorrentSettings Settings(Action<QBittorrentSettings>? change = null)
    {
        var settings = new QBittorrentSettings { Url = FakeQBittorrent.BaseUrl, Username = FakeQBittorrent.Username, ApiVersion = QBittorrentSettings.CurrentApi };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(QBittorrentSettings? settings = null, string? password = FakeQBittorrent.Password, bool enabled = true, int groupId = GroupLevels.User)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = "qbittorrent", Enabled = enabled, Order = 4, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(QBittorrentSettings.Section, settings ?? Settings(), Cancel);
        if (password is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(QBittorrentSettings.PasswordSecret, password, Cancel);
        }
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("qbt"), groupId));

    /// <summary>A signed-in caller as an open settings page knows them (with their session).</summary>
    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("qbt-admin"), groupId);
        (await _factory.SignedInClientAsync(user)).Dispose();
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private Task<CurrentUser> AdminAsync() => CallerAsync(GroupLevels.Admin);

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public void The_widget_is_registered_with_organizrs_keys()
    {
        var widget = Assert.Single(HomePort.Web.Homepage.HomepageWidgets.Discover().All, w => w.Type == "qbittorrent");

        Assert.Equal("homepageqBittorrentEnabled", widget.EnabledKey);
        Assert.Equal(QBittorrentSettings.Section, widget.SettingsSection);
        Assert.Equal("/admin/homepage/qbittorrent", widget.Attribute.SettingsPage);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order()
    {
        using var guest = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.Conflict, (await GetAsync(guest, DataPath)).Status);
        (await CompatCalls.GetAsync(guest, QueuePath)).AssertError(HttpStatusCode.Conflict, "homepageqBittorrentEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, DataPath)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(power, DataPath)).Status);
        (await CompatCalls.GetAsync(power, QueuePath)).AssertError(HttpStatusCode.UnprocessableEntity, "qBittorrentURL was not supplied");
        Assert.Empty(_qbt.Requests);
    }

    [Fact]
    public async Task The_card_shows_speeds_and_the_filtered_capped_list_without_secrets()
    {
        _qbt.Torrents = FakeQBittorrent.Sample();
        foreach (var i in Enumerable.Range(1, 30))
        {
            _qbt.Torrents.Add(FakeQBittorrent.Torrent($"Extra {i}", "downloading", 0.5));
        }
        await SetUpAsync(Settings(s => { s.HideSeeding = true; s.HideCompleted = true; s.SortOrder = "name"; s.ReverseSorting = true; }));
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.True(data.GetProperty("ok").GetBoolean());
        Assert.Equal("2.0 MiB/s", data.GetProperty("download").GetString());
        Assert.Equal("50 KiB/s", data.GetProperty("upload").GetString());
        Assert.Equal("and 8 more", data.GetProperty("more").GetString());
        var torrents = data.GetProperty("torrents").EnumerateArray().ToList();
        Assert.Equal(QBittorrentCard.MaxTorrents, torrents.Count);
        Assert.DoesNotContain(torrents, t => t.GetProperty("name").GetString() is "Ubuntu desktop" or "Fedora workstation" or "Arch iso" or "Mint cinnamon" or "FreeBSD dvd");
        var debian = torrents.Single(t => t.GetProperty("name").GetString() == "Debian netinst");
        Assert.Equal(45.6, debian.GetProperty("percent").GetDouble());
        Assert.Equal("45.6%", debian.GetProperty("percentText").GetString());
        Assert.Equal("Downloading", debian.GetProperty("state").GetString());
        Assert.Equal("2h 3m", debian.GetProperty("eta").GetString());
        Assert.Equal("1.5 GiB", debian.GetProperty("size").GetString());
        Assert.Equal("0.50", debian.GetProperty("ratio").GetString());
        Assert.True(torrents.Single(t => t.GetProperty("name").GetString() == "Gentoo stage3").GetProperty("error").GetBoolean());
        Assert.Contains("GET /api/v2/torrents/info?sort=name&reverse=true", _qbt.Requests);
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task The_compat_queue_returns_qbittorrents_objects_filtered_and_without_passkeys()
    {
        await SetUpAsync(Settings(s => s.HideSeeding = true));
        using var user = await UserAsync();

        using var response = await user.GetAsync(new Uri(QueuePath, UriKind.Relative), Cancel);
        var result = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        result.AssertSuccess(null);
        var content = result.Data.GetProperty("content");
        Assert.False(content.GetProperty("historyItems").GetBoolean());
        var items = content.GetProperty("queueItems").EnumerateArray().ToList();
        Assert.Equal(["downloading", "pausedUP", "stoppedUP", "pausedDL", "missingFiles"], items.Select(i => i.GetProperty("state").GetString()));
        Assert.Equal("/downloads", items[0].GetProperty("save_path").GetString());
        Assert.False(items[0].TryGetProperty("tracker", out _));
        Assert.False(items[0].TryGetProperty("magnet_uri", out _));
        Assert.Contains("GET /api/v2/torrents/info?sort=eta&reverse=false", _qbt.Requests);
        AssertNoSecrets(result.Data.GetRawText());
    }

    [Fact]
    public async Task The_session_is_reused_and_renewed_when_qbittorrent_forgets_it()
    {
        _qbt.CookieName = "QBT_SID_8080";
        await SetUpAsync();
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(user, DataPath)).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(user, DataPath)).Status);
        Assert.Equal(1, _qbt.Logins);

        _qbt.ExpireSessions();
        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);
        Assert.Equal(2, _qbt.Logins);
    }

    [Fact]
    public async Task A_refused_login_answers_409_and_is_not_retried_at_once()
    {
        await SetUpAsync(password: "wrong-synthetic-password");
        using var user = await UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Conflict, QBittorrentCompat.NoSessionMessage);
        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("didn't accept the username and password", JsonElement.Parse(body).GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        Assert.Equal(1, _qbt.Logins);
        Assert.DoesNotContain(_qbt.Requests, r => r.Contains("torrents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_legacy_api_uses_the_old_paths_and_speeds_fall_back_to_the_torrents()
    {
        _qbt.TransferFails = true;
        await SetUpAsync(Settings(s => s.ApiVersion = QBittorrentSettings.LegacyApi));
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("POST /login", _qbt.Requests);
        Assert.Contains("GET /query/torrents?sort=eta&reverse=false", _qbt.Requests);
        Assert.Equal("1.0 MiB/s", JsonElement.Parse(body).GetProperty("download").GetString());
        Assert.Equal("20 KiB/s", JsonElement.Parse(body).GetProperty("upload").GetString());
    }

    [Fact]
    public async Task An_unreachable_qbittorrent_gives_502_and_500_without_leaking_the_error()
    {
        _qbt.Down = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, QBittorrentCompat.ConnectErrorMessage);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Repeated_property_names_are_an_unreadable_answer_not_a_crash()
    {
        _qbt.RawTorrents = """[{"name":"Debian","state":"downloading","state":"uploading","progress":0.5}]""";
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, _) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, QBittorrentCompat.ResponseErrorMessage);
    }

    [Fact]
    public async Task Huge_speeds_saturate_instead_of_overflowing()
    {
        _qbt.TransferFails = true;
        _qbt.RawTorrents = """
            [{"name":"a","state":"downloading","progress":0.5,"dlspeed":1e19,"upspeed":-5,"size":1e19,"eta":1e19},
             {"name":"b","state":"downloading","progress":0.5,"dlspeed":1e19,"upspeed":1e19}]
            """;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("8192 PiB/s", data.GetProperty("download").GetString());
        Assert.Equal("8192 PiB/s", data.GetProperty("upload").GetString());
        Assert.Equal("∞", data.GetProperty("torrents")[0].GetProperty("eta").GetString());
        Assert.Equal(long.MaxValue, QBittorrentTorrent.SaturatingSum([long.MaxValue, long.MaxValue, 1]));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    public async Task A_corrupt_compressed_body_through_the_real_handler_is_a_failed_request(string encoding)
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(Cancel);
            var stream = connection.GetStream();
            var buffer = new byte[8192];
            var received = string.Empty;
            while (!received.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, Cancel);
                if (read == 0)
                {
                    return;
                }

                received += System.Text.Encoding.ASCII.GetString(buffer, 0, read);
            }

            byte[] junk = [.. "this is not compressed at all, just junk bytes"u8, 0xFF, 0x00, 0x13, 0x37, 0xFE];
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: {encoding}\r\nContent-Length: {junk.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head), Cancel);
            await stream.WriteAsync(junk, Cancel);
        }, Cancel);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddIntegrationClient(QBittorrentSource.ClientName);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IntegrationClients>()
            .Create<QBittorrentClient>(QBittorrentSource.ClientName, IntegrationServer.Create($"http://127.0.0.1:{port}")!);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetTorrentsAsync(true, "SID=synthetic", "eta", false, Cancel));

        Assert.True(QBittorrentCompat.IsTransport(exception));
        await server;
    }

    [Fact]
    public async Task The_compat_queue_refuses_cross_site_browser_requests()
    {
        await SetUpAsync();
        using var user = await UserAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(QueuePath, UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        (await CompatCalls.SendAsync(user, request)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Empty(_qbt.Requests);
    }

    [Fact]
    public async Task The_compat_test_route_is_for_co_admins_and_follows_the_spec()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/qbittorrent", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "qBittorrent URL is not defined");

        await SetUpAsync(enabled: false);
        (await CompatCalls.PostAsync(user, "/api/v2/test/qbittorrent", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/qbittorrent", new { })).AssertSuccess("API Connection succeeded");

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/test/qbittorrent", UriKind.Relative)) { Content = new StringContent("{}") };
        crossSite.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Unauthorized, (await CompatCalls.SendAsync(coAdmin, crossSite)).Status);
        Assert.Equal(1, _qbt.Logins);
    }

    [Fact]
    public async Task The_homepage_renders_the_card_for_callers_who_may_see_it()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await SetUpAsync(Settings(s => s.RefreshMs = 15_000));
        using var user = await UserAsync();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-widget=\"qbittorrent\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"15000\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-percent=\"percent\"", page, StringComparison.Ordinal);
        // Each torrent's progress bar is named after the torrent for screen readers.
        Assert.Matches("role=\"progressbar\"[^>]*data-hp-attr=\"[^\"]*aria-label:name[;\"]", page);
        AssertNoSecrets(page);
    }

    [Fact]
    public async Task Saving_keeps_the_stored_password_only_for_the_same_connection()
    {
        await SetUpAsync(Settings(s => { s.SocksEnabled = true; s.SocksGroupId = 3; }));
        await using var scope = _factory.Services.CreateAsyncScope();
        var admin = await AdminAsync();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();

        Assert.Null(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.HideSeeding = true), SecretStore.Masked, Cancel));
        Assert.Equal(QBittorrentAdmin.ReenterPassword,
            (await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(QBittorrentAdmin.ReenterPassword,
            (await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.DisableCertCheck = true), null, Cancel))?.Message);
        Assert.Equal(QBittorrentAdmin.ReenterPassword,
            (await QBittorrentAdmin.TestAsync(scope.ServiceProvider, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel)).Message);
        Assert.Empty(_qbt.Requests);

        Assert.NotNull(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.SortOrder = "eta&limit=1"), SecretStore.Masked, Cancel));
        Assert.NotNull(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.RefreshMs = 1000), SecretStore.Masked, Cancel));
        Assert.NotNull(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.Url = "ftp://qbt.test"), "new-synthetic", Cancel));

        Assert.Null(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.Url = "http://elsewhere.test"), "new-synthetic", Cancel));
        var saved = await settings.GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, Cancel);
        Assert.Equal(("http://elsewhere.test", true, 3, false), (saved.Url, saved.SocksEnabled, saved.SocksGroupId, saved.HideSeeding));
        Assert.Equal("new-synthetic", await secrets.GetAsync(QBittorrentSettings.PasswordSecret, Cancel));
    }

    [Fact]
    public async Task Co_admins_change_the_card_options_but_not_the_connection_or_the_password()
    {
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        var attempt = Settings(s =>
        {
            (s.Url, s.Username, s.ApiVersion) = ("http://attacker.test", "other", QBittorrentSettings.LegacyApi);
            (s.DisableCertCheck, s.UseCustomCertificate) = (true, true);
            (s.HideSeeding, s.SortOrder) = (true, "name");
        });

        Assert.Null(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, coAdmin, attempt, "stolen-synthetic", Cancel));
        var (test, message) = await QBittorrentAdmin.TestAsync(scope.ServiceProvider, coAdmin, attempt, SecretStore.Masked, Cancel);

        var saved = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, Cancel);
        Assert.Equal((FakeQBittorrent.BaseUrl, FakeQBittorrent.Username, QBittorrentSettings.CurrentApi, false, false),
            (saved.Url, saved.Username, saved.ApiVersion, saved.DisableCertCheck, saved.UseCustomCertificate));
        Assert.Equal((true, "name"), (saved.HideSeeding, saved.SortOrder));
        Assert.Equal(FakeQBittorrent.Password, await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(QBittorrentSettings.PasswordSecret, Cancel));
        Assert.Equal((false, QBittorrentAdmin.OnlyAdminsTest), (test, message));
        Assert.Empty(_qbt.Requests);
        Assert.Equal("qBittorrent settings", Assert.Single(await _factory.AuditAsync("homepage.update")).Detail);
    }

    [Fact]
    public async Task Tightening_the_certificate_check_keeps_the_stored_password()
    {
        await SetUpAsync(Settings(s => s.DisableCertCheck = true));
        await using var scope = _factory.Services.CreateAsyncScope();
        var admin = await AdminAsync();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();

        // No check, then the uploaded CA, then the normal check: each one stricter.
        Assert.True((await QBittorrentAdmin.TestAsync(scope.ServiceProvider, admin, Settings(s => s.UseCustomCertificate = true), SecretStore.Masked, Cancel)).Ok);
        Assert.Null(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.UseCustomCertificate = true), SecretStore.Masked, Cancel));
        Assert.Null(await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(), SecretStore.Masked, Cancel));

        Assert.Equal(QBittorrentAdmin.ReenterPassword,
            (await QBittorrentAdmin.SaveAsync(scope.ServiceProvider, admin, Settings(s => s.UseCustomCertificate = true), SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(FakeQBittorrent.Password, await secrets.GetAsync(QBittorrentSettings.PasswordSecret, Cancel));
    }

    [Fact]
    public async Task The_admin_test_uses_the_form_and_the_stored_password()
    {
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var admin = await AdminAsync();

        var ok = await QBittorrentAdmin.TestAsync(scope.ServiceProvider, admin, Settings(s => s.HideSeeding = true), SecretStore.Masked, Cancel);
        var refused = await QBittorrentAdmin.TestAsync(scope.ServiceProvider, admin, Settings(), "wrong-synthetic-password", Cancel);

        Assert.Equal((true, "Connected. qBittorrent has 8 torrent(s)."), ok);
        Assert.False(refused.Ok);
        Assert.Equal(2, _qbt.Logins);
    }

    [Fact]
    public async Task The_saved_settings_and_password_are_read_as_one_snapshot()
    {
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Task? save = null;

        var (settings, password) = await SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var read = await services.GetRequiredService<SettingsStore>().GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, Cancel);
            // An admin saves another connection and its password between the two reads.
            save = Task.Run(() => SaveConnectionAsync("http://moved.test", "moved-synthetic-password"), Cancel);
            await Task.WhenAny(save, Task.Delay(500, Cancel));
            return (read, await services.GetRequiredService<SecretStore>().GetAsync(QBittorrentSettings.PasswordSecret, Cancel));
        }, Cancel);
        await save!;
        var after = await QBittorrentSource.ReadSavedAsync(services, Cancel);

        Assert.Equal((FakeQBittorrent.BaseUrl, FakeQBittorrent.Password), (settings.Url, password));
        Assert.Equal(("http://moved.test", "moved-synthetic-password"), (after.Settings.Url, after.Password));
    }

    [Fact]
    public async Task Reading_the_settings_is_over_before_qbittorrent_is_called()
    {
        await SetUpAsync();
        // Writing while qBittorrent is answering only works if nothing still holds the database for the read.
        var writes = 0;
        _qbt.DuringLogin = async () =>
        {
            await SaveConnectionAsync(FakeQBittorrent.BaseUrl, FakeQBittorrent.Password, commandTimeoutSeconds: 2);
            writes++;
        };
        await using var scope = _factory.Services.CreateAsyncScope();
        var admin = await AdminAsync();
        using var user = await UserAsync();

        var test = await QBittorrentAdmin.TestAsync(scope.ServiceProvider, admin, Settings(), SecretStore.Masked, Cancel);
        var card = await GetAsync(user, DataPath);

        Assert.True(test.Ok, test.Message);
        Assert.Equal(HttpStatusCode.OK, card.Status);
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task The_login_pause_starts_when_the_refusal_arrives()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        // A slow login: the refusal comes 20 seconds after it was sent.
        _qbt.DuringLogin = () =>
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            return Task.CompletedTask;
        };
        using var sessions = new QBittorrentSessions(clock);
        using var http = new HttpClient(_qbt, disposeHandler: false) { BaseAddress = new Uri(FakeQBittorrent.BaseUrl + "/") };
        var client = new QBittorrentClient(http);

        Assert.Equal(QBittorrentOutcome.NoSession, (await sessions.LoadQueueAsync(client, Settings(), "wrong-synthetic-password", Cancel)).Outcome);
        clock.Advance(QBittorrentSessions.RefusedLoginPause - TimeSpan.FromSeconds(1));
        Assert.Equal(QBittorrentOutcome.NoSession, (await sessions.LoadQueueAsync(client, Settings(), "wrong-synthetic-password", Cancel)).Outcome);
        Assert.Equal(1, _qbt.Logins);

        clock.Advance(TimeSpan.FromSeconds(2));
        await sessions.LoadQueueAsync(client, Settings(), "wrong-synthetic-password", Cancel);
        Assert.Equal(2, _qbt.Logins);
    }

    private async Task SaveConnectionAsync(string url, string password, int commandTimeoutSeconds = 30)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.Database.SetCommandTimeout(commandTimeoutSeconds);
        await AdminWrite.RunAsync(db, async () =>
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(QBittorrentSettings.Section, Settings(s => s.Url = url), Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(QBittorrentSettings.PasswordSecret, password, Cancel);
            return null;
        }, Cancel);
    }

    [Fact]
    public async Task The_settings_page_is_for_co_admins_and_never_shows_the_password()
    {
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();

        var (status, page) = await GetAsync(coAdmin, "/admin/homepage/qbittorrent");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Web UI URL", page, StringComparison.Ordinal);
        Assert.Contains("Only admins can change the connection", page, StringComparison.Ordinal);
        AssertNoSecrets(page);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, "/admin/homepage/qbittorrent")).Status);
        using var admin = await UserAsync(GroupLevels.Admin);
        Assert.DoesNotContain("Only admins can change the connection", (await GetAsync(admin, "/admin/homepage/qbittorrent")).Body, StringComparison.Ordinal);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == "/admin/homepage/qbittorrent").Group);
    }

    [Theory]
    [InlineData("SID=abc123; HttpOnly; path=/", "SID=abc123")]
    [InlineData("QBT_SID_8080=xyz; path=/", "QBT_SID_8080=xyz")]
    [InlineData("other=1; path=/", null)]
    [InlineData("SID=; path=/", null)]
    public void The_session_cookie_is_read_from_set_cookie(string header, string? expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("Set-Cookie", header);

        Assert.Equal(expected, QBittorrentClient.SessionCookie(response));
    }

    [Fact]
    public void Sizes_and_times_are_formatted_like_qbittorrent()
    {
        Assert.Equal("512 B", QBittorrentCard.Bytes(512));
        Assert.Equal("1.5 KiB", QBittorrentCard.Bytes(1536));
        Assert.Equal("200 MiB", QBittorrentCard.Bytes(200L * 1024 * 1024));
        Assert.Equal("45s", QBittorrentCard.Eta(45));
        Assert.Equal("3d 4h", QBittorrentCard.Eta((3 * 24 + 4) * 3600));
        Assert.Equal("∞", QBittorrentCard.Eta(QBittorrentTorrent.InfiniteEta));
        Assert.Null(QBittorrentCard.Eta(0));
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakeQBittorrent.Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-passkey", text, StringComparison.Ordinal);
        Assert.DoesNotContain("session1", text, StringComparison.Ordinal);
    }
}
