using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Pihole;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Pihole;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.DnsWidgets;

public sealed class PiholeWidgetTests : IDisposable
{
    private const string StatsPath = "/api/v2/homepage/pihole/stats";
    private const string DataPath = "/homepage/data/pihole";
    private const string TestPath = "/api/v2/test/pihole";

    private readonly FakePihole _pihole = new();
    private readonly HomePortFactory _factory;

    public PiholeWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(PiholeSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _pihole);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _pihole.Dispose();
    }

    private static PiholeSettings Settings(Action<PiholeSettings>? change = null)
    {
        var settings = new PiholeSettings { Url = FakePihole.BaseUrl };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(PiholeSettings? settings = null, string? token = FakePihole.Password, bool enabled = true, int groupId = GroupLevels.User)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (!await db.HomepageItems.AnyAsync(i => i.Type == PiholeWidget.TypeId, Cancel))
        {
            db.HomepageItems.Add(new HomepageItem { Type = PiholeWidget.TypeId, Enabled = enabled, Order = 20, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
        }

        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(PiholeSettings.Section, settings ?? Settings(), Cancel);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.ApplyAsync(PiholeSettings.TokenSecret, token ?? string.Empty, Cancel);
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("pihole"), groupId));

    /// <summary>A signed-in caller as an open admin page knows them (with their session).</summary>
    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("pihole-admin"), groupId);
        (await _factory.SignedInClientAsync(user)).Dispose();
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetHomepageDataAsync(new Uri(path, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public void The_widget_is_registered_with_organizrs_keys()
    {
        var widget = Assert.Single(HomePort.Web.Homepage.HomepageWidgets.Discover().All, w => w.Type == "pihole");

        Assert.Equal("homepagePiholeEnabled", widget.EnabledKey);
        Assert.Equal(PiholeSettings.Section, widget.SettingsSection);
        Assert.Equal("/admin/homepage/pihole", widget.Attribute.SettingsPage);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order()
    {
        using var guest = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.Conflict, (await GetAsync(guest, DataPath)).Status);
        (await CompatCalls.GetAsync(guest, StatsPath)).AssertError(HttpStatusCode.Conflict, "homepagePiholeEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, DataPath)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(power, DataPath)).Status);
        (await CompatCalls.GetAsync(power, StatsPath)).AssertError(HttpStatusCode.UnprocessableEntity, "piholeURL was not supplied");
        Assert.Empty(_pihole.Requests);
    }

    [Fact]
    public async Task The_card_shows_the_numbers_and_top_blocked_domains_and_keeps_the_session_out_of_urls()
    {
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.True(data.GetProperty("showTitle").GetBoolean());
        var block = Assert.Single(data.GetProperty("blocks").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, block.GetProperty("name").ValueKind);
        Assert.Equal("46.2%", block.GetProperty("percentText").GetString());
        var lines = block.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("label").GetString()!, l => l.GetProperty("value").GetString());
        Assert.Equal("7,497", lines["Total queries"]);
        Assert.Equal("3,465", lines["Blocked"]);
        Assert.Equal("104,994", lines["Domains on blocklists"]);
        Assert.Equal("10", lines["Active clients"]);
        Assert.Equal(["ads.example", "tracker.example"], block.GetProperty("top").EnumerateArray().Select(d => d.GetProperty("domain").GetString()));
        Assert.Contains("POST pihole.test/api/auth", _pihole.Requests);
        Assert.Contains("GET pihole.test/api/stats/top_domains?blocked=true&count=5", _pihole.Requests);
        Assert.DoesNotContain(_pihole.Requests, r => r.Contains("sid", StringComparison.OrdinalIgnoreCase) || r.Contains(FakePihole.Password, StringComparison.Ordinal));
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task The_compat_route_answers_with_pi_holes_names_and_only_for_homeports_own_pages()
    {
        await SetUpAsync(Settings(s => s.ShowTopBlocked = false));
        using var user = await UserAsync();

        using var response = await user.GetAsync(new Uri(StatsPath, UriKind.Relative), Cancel);
        var result = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Equal(["no-cache", "private"], response.Headers.CacheControl?.ToString().Split(", ").Order());
        result.AssertSuccess(null);
        var pihole = Assert.Single(result.Data.GetProperty("content").EnumerateArray());
        Assert.Equal("pihole.test", pihole.GetProperty("name").GetString());
        Assert.Equal(7497, pihole.GetProperty("queries").GetProperty("total").GetInt64());
        Assert.Equal(46.22, pihole.GetProperty("queries").GetProperty("percent_blocked").GetDouble());
        Assert.Equal(104994, pihole.GetProperty("gravity").GetProperty("domains_being_blocked").GetInt64());
        Assert.Empty(pihole.GetProperty("top_blocked").EnumerateArray());
        Assert.True(result.Data.GetProperty("options").GetProperty("title").GetBoolean());
        Assert.DoesNotContain(_pihole.Requests, r => r.Contains("top_domains", StringComparison.Ordinal));
        AssertNoSecrets(result.Data.GetRawText());

        var before = _pihole.Requests.Count;
        using var crossSite = new HttpRequestMessage(HttpMethod.Get, new Uri(StatsPath, UriKind.Relative));
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        (await CompatCalls.SendAsync(user, crossSite)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {StatsPath}");
        Assert.Equal(before, _pihole.Requests.Count);
    }

    [Fact]
    public async Task Several_pi_holes_each_use_their_own_password_and_can_be_combined()
    {
        await SetUpAsync(Settings(s => s.Url = $"{FakePihole.BaseUrl}, {FakePihole.SecondUrl}"), token: $"{FakePihole.Password},{FakePihole.SecondPassword}");
        using var user = await UserAsync();

        var apart = JsonElement.Parse((await GetAsync(user, DataPath)).Body).GetProperty("blocks").EnumerateArray().ToList();

        Assert.Equal(["pihole.test", "pihole2.test:8080"], apart.Select(b => b.GetProperty("name").GetString()));
        Assert.Equal("25.0%", apart[1].GetProperty("percentText").GetString());

        await SetUpAsync(Settings(s => { s.Url = $"{FakePihole.BaseUrl},{FakePihole.SecondUrl}"; s.Combine = true; }), token: $"{FakePihole.Password},{FakePihole.SecondPassword}");
        var combined = Assert.Single(JsonElement.Parse((await GetAsync(user, DataPath)).Body).GetProperty("blocks").EnumerateArray());

        Assert.Equal("2 Pi-holes", combined.GetProperty("name").GetString());
        Assert.Equal("43.7%", combined.GetProperty("percentText").GetString());
        var lines = combined.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("label").GetString()!, l => l.GetProperty("value").GetString());
        Assert.Equal(("8,497", "3,715"), (lines["Total queries"], lines["Blocked"]));
        var top = combined.GetProperty("top")[0];
        Assert.Equal(("ads.example", "1,000"), (top.GetProperty("domain").GetString(), top.GetProperty("count").GetString()));
    }

    [Fact]
    public async Task A_wrong_password_is_a_409_and_a_problem_line()
    {
        await SetUpAsync(token: "wrong-synthetic-password");
        using var user = await UserAsync();

        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Conflict, PiholeCompat.CredentialsErrorMessage);
        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("refused the password", JsonElement.Parse(body).GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        Assert.Equal(1, _pihole.Logins);
        Assert.DoesNotContain(_pihole.Requests, r => r.Contains("stats", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pi_hole_without_a_password_needs_no_session_and_one_with_a_password_wants_it()
    {
        _pihole.Open.Add("pihole.test");
        await SetUpAsync(token: null);
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(user, DataPath)).Status);
        Assert.Equal(0, _pihole.Logins);

        _pihole.Open.Clear();
        await SetUpAsync(Settings(s => s.ShowTopBlocked = false), token: null);
        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Conflict, PiholeCompat.CredentialsErrorMessage);
    }

    [Fact]
    public async Task An_unreachable_pi_hole_gives_502_and_500_without_leaking_the_error()
    {
        _pihole.Down = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, PiholeCompat.ConnectErrorMessage);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"queries":{"total":1,"total":2,"blocked":0}}""")]
    [InlineData("""{"queries":{"total":"lots","blocked":1}}""")]
    [InlineData("""[1,2,3]""")]
    public async Task An_unreadable_summary_is_a_failed_request_not_a_crash(string summary)
    {
        _pihole.RawSummary = summary;
        await SetUpAsync();
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Conflict, PiholeCompat.ResponseErrorMessage);
    }

    [Fact]
    public async Task The_session_is_reused_renewed_once_and_logged_out_when_the_password_changes()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var (connections, clients, server) = Direct(clock);

        Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, true, false, Cancel)).Outcome);
        clock.Advance(PiholeConnections.ResultLifetime);
        Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, true, false, Cancel)).Outcome);
        Assert.Equal((1, 1), (_pihole.Logins, _pihole.OpenSessions));

        _pihole.ExpireSessions();
        clock.Advance(PiholeConnections.ResultLifetime);
        Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, true, false, Cancel)).Outcome);
        // The forgotten session is ended there too, in case Pi-hole still counts it.
        Assert.Equal((2, 1), (_pihole.Logins, _pihole.Logouts));

        // A new password for the same Pi-hole: the old configuration's session is ended there.
        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, "new-synthetic-password", true, false, Cancel)).Outcome);
        Assert.Equal((2, 0), (_pihole.Logouts, _pihole.OpenSessions));
        Assert.Equal(1, connections.Count);
    }

    [Fact]
    public async Task Sessions_never_pile_up_beyond_the_cache()
    {
        _pihole.MaxSessions = 100;
        var (connections, clients, _) = Direct(new ManualClock(DateTimeOffset.UnixEpoch));

        foreach (var i in Enumerable.Range(1, PiholeConnections.MaxEntries + 3))
        {
            var server = IntegrationServer.Create($"http://pihole{i}.example")!;
            Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel)).Outcome);
        }

        Assert.Equal(PiholeConnections.MaxEntries, connections.Count);
        Assert.Equal(PiholeConnections.MaxEntries, _pihole.OpenSessions);
        Assert.Equal(3, _pihole.Logouts);
    }

    [Fact]
    public async Task A_refused_sign_in_waits_before_it_is_tried_again()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var (connections, clients, server) = Direct(clock);

        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, "wrong-synthetic", false, false, Cancel)).Outcome);
        clock.Advance(PiholeConnections.RefusedLoginPause - TimeSpan.FromSeconds(1));
        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, "wrong-synthetic", false, false, Cancel)).Outcome);
        Assert.Equal(1, _pihole.Logins);

        // Past the pause and past the cached refusal.
        clock.Advance(PiholeConnections.ResultLifetime);
        await connections.GetStatsAsync(clients, server, "wrong-synthetic", false, false, Cancel);
        Assert.Equal(2, _pihole.Logins);
    }

    [Fact]
    public async Task A_top_list_that_cant_be_had_leaves_the_numbers_on_the_card()
    {
        _pihole.TopDown = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var block = Assert.Single(JsonElement.Parse(body).GetProperty("blocks").EnumerateArray());
        Assert.Equal("46.2%", block.GetProperty("percentText").GetString());
        Assert.Empty(block.GetProperty("top").EnumerateArray());
        compat.AssertSuccess(null);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));

        // A top list that never finishes arriving is cut off by the deadline, the numbers stay.
        _pihole.TopDown = false;
        _pihole.StallTop = true;
        var (connections, clients, server) = Direct(new ManualClock(DateTimeOffset.UnixEpoch), TimeSpan.FromSeconds(1));
        var result = await connections.GetStatsAsync(clients, server, FakePihole.Password, true, false, Cancel);

        Assert.Equal(PiholeOutcome.Ok, result.Outcome);
        Assert.Equal(7497, result.Stats!.Total);
        Assert.Empty(result.Stats.TopBlocked);
    }

    [Fact]
    public async Task Saving_other_pi_holes_logs_out_the_sessions_of_the_old_ones()
    {
        await SetUpAsync();
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        using var adminClient = await UserAsync(GroupLevels.Admin);
        var connections = _factory.Services.GetRequiredService<PiholeConnections>();
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(user, DataPath)).Status);
        Assert.Equal(1, _pihole.OpenSessions);

        // A change that keeps the Pi-hole as it is keeps its session.
        Assert.Null(await InScopeAsync(s => PiholeAdmin.SaveAsync(s, coAdmin, new PiholeForm(Settings(x => x.Combine = true), SecretStore.Masked), Cancel)));
        Assert.Equal((1, 0), (_pihole.OpenSessions, _pihole.Logouts));

        // The settings page: another Pi-hole.
        Assert.Null(await InScopeAsync(s => PiholeAdmin.SaveAsync(s, admin, new PiholeForm(Settings(x => x.Url = FakePihole.SecondUrl), FakePihole.SecondPassword), Cancel)));
        Assert.Equal((0, 1, 0), (_pihole.OpenSessions, _pihole.Logouts, connections.Count));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(user, DataPath)).Status);
        Assert.Equal(1, _pihole.OpenSessions);

        // The config API: the list cleared.
        (await CompatCalls.PutAsync(adminClient, "/api/v2/config", new System.Text.Json.Nodes.JsonObject { ["piholeURL"] = "" })).AssertSuccess("Config items updated");
        Assert.Equal((0, 2, 0), (_pihole.OpenSessions, _pihole.Logouts, connections.Count));
    }

    [Fact]
    public async Task A_session_pi_hole_refuses_right_after_sign_in_is_logged_out_and_not_signed_in_again_at_once()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var (connections, clients, server) = Direct(clock);
        _pihole.RejectSessions = true;

        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel)).Outcome);
        Assert.Equal((1, 1, 0), (_pihole.Logins, _pihole.Logouts, _pihole.OpenSessions));

        // Past the cached answer but within the pause: no new sign-in, so no new seat.
        clock.Advance(PiholeConnections.ResultLifetime);
        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel)).Outcome);
        Assert.Equal(1, _pihole.Logins);

        // A connection test signs in on its own and ends that session too.
        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, true, Cancel)).Outcome);
        Assert.Equal((2, 2, 0), (_pihole.Logins, _pihole.Logouts, _pihole.OpenSessions));

        // A reused session that stops working: it's ended, and so is the second sign-in's session.
        _pihole.RejectSessions = false;
        clock.Advance(PiholeConnections.RefusedLoginPause);
        Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel)).Outcome);
        _pihole.RejectSessions = true;
        clock.Advance(PiholeConnections.ResultLifetime);
        Assert.Equal(PiholeOutcome.CredentialsRejected, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel)).Outcome);
        Assert.Equal((4, 4, 0), (_pihole.Logins, _pihole.Logouts, _pihole.OpenSessions));
        clock.Advance(PiholeConnections.ResultLifetime);
        await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel);
        Assert.Equal(4, _pihole.Logins);
    }

    [Fact]
    public async Task A_connection_test_signs_in_on_its_own_and_logs_out_again()
    {
        var (connections, clients, server) = Direct(new ManualClock(DateTimeOffset.UnixEpoch));
        await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel);

        Assert.Equal(PiholeOutcome.Ok, (await connections.GetStatsAsync(clients, server, FakePihole.Password, false, true, Cancel)).Outcome);

        Assert.Equal(2, _pihole.Logins);
        Assert.Equal(1, _pihole.Logouts);
        Assert.Equal(1, _pihole.OpenSessions);
    }

    [Fact]
    public async Task A_stalled_body_is_cut_off_by_the_deadline()
    {
        _pihole.StallSummary = true;
        var (connections, clients, server) = Direct(new ManualClock(DateTimeOffset.UnixEpoch), TimeSpan.FromSeconds(1));
        var started = DateTime.UtcNow;

        var result = await connections.GetStatsAsync(clients, server, FakePihole.Password, false, false, Cancel);

        Assert.Equal(PiholeOutcome.Unreachable, result.Outcome);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Admins_retype_the_password_to_move_it_and_co_admins_only_change_the_card()
    {
        await SetUpAsync(Settings(s => s.RefreshMs = 30_000));
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);

        Task<HomePort.Web.Admin.AdminError?> SaveAsync(CurrentUser caller, PiholeSettings settings, string? token = SecretStore.Masked) =>
            InScopeAsync(s => PiholeAdmin.SaveAsync(s, caller, new PiholeForm(settings, token), Cancel));

        Assert.Equal(PiholeAdmin.ReenterToken, (await SaveAsync(admin, Settings(s => s.Url = "http://elsewhere.test")))?.Message);
        Assert.Equal(PiholeAdmin.ReenterToken, (await SaveAsync(admin, Settings(s => s.DisableCertCheck = true)))?.Message);
        Assert.Equal(PiholeAdmin.ReenterToken, (await SaveAsync(admin, Settings(s => s.Url += "," + FakePihole.SecondUrl)))?.Message);
        Assert.NotNull(await SaveAsync(admin, Settings(s => s.Url = "ftp://pihole.test")));
        Assert.Null(await SaveAsync(admin, Settings(s => s.Url = FakePihole.BaseUrl + "/ ")));

        Assert.Null(await SaveAsync(coAdmin, Settings(s => { s.Url = "http://attacker.test"; s.DisableCertCheck = true; s.Combine = true; s.HeaderToggle = false; }), "stolen"));
        var stored = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<PiholeSettings>(PiholeSettings.Section, Cancel));
        Assert.Equal((FakePihole.BaseUrl + "/", false, true, false), (stored.Url, stored.DisableCertCheck, stored.Combine, stored.HeaderToggle));
        Assert.Equal(FakePihole.Password, await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, Cancel)));

        Assert.Null(await SaveAsync(admin, Settings(s => s.Url = FakePihole.SecondUrl), FakePihole.SecondPassword));
        Assert.Equal(FakePihole.SecondPassword, await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, Cancel)));
        Assert.Empty(_pihole.Requests);
        Assert.Equal(3, (await _factory.AuditAsync("homepage.update")).Count);
    }

    [Fact]
    public async Task The_admin_test_uses_the_form_and_the_stored_password_only_where_it_belongs()
    {
        await SetUpAsync();
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);

        Task<(bool Ok, string Message)> TestAsync(CurrentUser caller, PiholeSettings settings, string? token = SecretStore.Masked) =>
            InScopeAsync(s => PiholeAdmin.TestAsync(s, caller, new PiholeForm(settings, token), Cancel));

        Assert.Equal((true, "Connected to 1 Pi-hole(s): 7,497 queries, 3,465 blocked."), await TestAsync(admin, Settings()));
        Assert.Equal((false, PiholeAdmin.ReenterToken), await TestAsync(admin, Settings(s => s.Url = "http://elsewhere.test")));
        Assert.False((await TestAsync(admin, Settings(), "wrong-synthetic")).Ok);
        // A co-admin's form is tested with the saved connection, whatever it says.
        Assert.True((await TestAsync(coAdmin, Settings(s => s.Url = "http://attacker.test"), "stolen")).Ok);
        Assert.DoesNotContain(_pihole.Requests, r => r.Contains("attacker", StringComparison.Ordinal) || r.Contains("elsewhere", StringComparison.Ordinal));
        Assert.Equal(0, _pihole.OpenSessions);
    }

    [Fact]
    public async Task The_compat_test_route_is_for_co_admins_and_logs_out_again()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, TestPath, new { })).AssertError(HttpStatusCode.UnprocessableEntity, "Pi-hole URL is not defined");

        await SetUpAsync(enabled: false);
        (await CompatCalls.PostAsync(user, TestPath, new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, TestPath, new { })).AssertSuccess(PiholeCompat.TestSucceeded);
        Assert.Equal((1, 1, 0), (_pihole.Logins, _pihole.Logouts, _pihole.OpenSessions));

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, new Uri(TestPath, UriKind.Relative)) { Content = new StringContent("{}") };
        crossSite.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Unauthorized, (await CompatCalls.SendAsync(coAdmin, crossSite)).Status);
        Assert.Equal(1, _pihole.Logins);
    }

    [Fact]
    public async Task The_settings_page_is_for_co_admins_and_never_shows_the_password()
    {
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();

        var (status, page) = await GetAsync(coAdmin, "/admin/homepage/pihole");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Pi-hole URL", page, StringComparison.Ordinal);
        AssertNoSecrets(page);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, "/admin/homepage/pihole")).Status);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == "/admin/homepage/pihole").Group);
    }

    [Theory]
    [InlineData("secret", 1, new[] { "secret" })]
    [InlineData("a,b", 1, new[] { "a,b" })]
    [InlineData("a,,c", 3, new[] { "a", null, "c" })]
    [InlineData("a", 2, new[] { "a", null })]
    [InlineData("", 1, new string?[] { null })]
    public void Passwords_pair_with_the_urls_in_order(string stored, int servers, string?[] expected) =>
        Assert.Equal(expected, PiholeSettings.Passwords(stored, servers));

    /// <summary>The connections and a client over the fake, without the web app, for timing-sensitive checks.</summary>
    private (PiholeConnections Connections, Func<IntegrationServer, PiholeClient> Clients, IntegrationServer Server) Direct(TimeProvider clock, TimeSpan? timeout = null)
    {
        PiholeClient Client(IntegrationServer server) =>
            new(new HttpClient(_pihole, disposeHandler: false) { BaseAddress = server.BaseUri, Timeout = timeout ?? TimeSpan.FromSeconds(30) });
        return (new PiholeConnections(clock), Client, IntegrationServer.Create(FakePihole.BaseUrl)!);
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakePihole.Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-sid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-csrf", text, StringComparison.Ordinal);
    }
}
