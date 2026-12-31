using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UniFi;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Unifi;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace HomePort.Tests;

public sealed class UnifiTests
{
    private const string DataUrl = "/homepage/data/unifi";
    private const string CompatUrl = "/api/v2/homepage/unifi/data";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HomePortFactory Factory(FakeUnifiController controller) => new()
    {
        TestServices = services =>
        {
            foreach (var tls in Enum.GetValues<IntegrationTls>())
            {
                services.AddHttpClient(IntegrationHttp.ClientName(UnifiConnect.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(controller.Handler);
            }
        },
    };

    private static async Task SetUpAsync(
        HomePortFactory factory, bool enabled = true, int groupId = GroupLevels.User, string? password = FakeUnifiController.Password, string site = "",
        string url = "https://unifi.test:8443")
    {
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "unifi", Enabled = enabled, Order = 1, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(UnifiSettings.Section,
                new { url, username = FakeUnifiController.Username, siteName = site, refreshMs = 60_000 }, Cancel);
        });
        if (password is not null)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(UnifiSettings.PasswordSecret, password, Cancel);
        }
    }

    /// <summary>A signed-in caller as an open settings page knows them (with their session).</summary>
    private static async Task<HomePort.Web.Auth.CurrentUser> CallerAsync(HomePortFactory factory, int groupId)
    {
        var user = await factory.AddUserAsync(CompatCalls.Unique("unifi-admin"), groupId);
        (await factory.SignedInClientAsync(user)).Dispose();
        var session = await factory.QueryAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Sessions, s => s.UserId == user.Id, Cancel));
        return new HomePort.Web.Auth.CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private static void AssertNoSecrets(string text, FakeUnifiController controller)
    {
        Assert.DoesNotContain(FakeUnifiController.Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain("unifises", text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeUnifiController.SessionCsrf, text, StringComparison.Ordinal);
        Assert.All(controller.SessionIds, id => Assert.DoesNotContain(id, text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_card_shows_each_subsystem_of_a_classic_controller()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-user", GroupLevels.User));

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var response = await user.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Contains("data-hp-list=\"subsystems\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"60000\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertNoSecrets(text, controller);
        Assert.DoesNotContain("203.0.113.7", text, StringComparison.Ordinal);
        var data = JsonElement.Parse(text);
        Assert.Equal("default", data.GetProperty("site").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("problem").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("failure").ValueKind);
        var subsystems = data.GetProperty("subsystems").EnumerateArray().ToList();
        Assert.Equal(["WiFi", "WAN", "Internet", "LAN", "VPN"], subsystems.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal(["ok", "ok", "warning", "error", "unknown"], subsystems.Select(s => s.GetProperty("status").GetString()));
        Assert.True(subsystems[0].GetProperty("ok").GetBoolean());
        Assert.True(subsystems[3].GetProperty("error").GetBoolean());
        Assert.Equal(
            ["Clients=14", "Guests=2", "Access points=3", "Received=200.0 Kbps", "Sent=1.0 Mbps"], Stats(subsystems[0]));
        Assert.Equal(
            ["Clients=21", "Gateways=1", "Gateway=Test Gateway", "ISP=Example ISP", "Download=10.0 Mbps", "Upload=2.0 Mbps"], Stats(subsystems[1]));
        Assert.Equal(
            ["Latency=12 ms", "Download=10.0 Mbps", "Upload=2.0 Mbps", "Speedtest down=250.4 Mbps", "Speedtest up=20.5 Mbps", "Speedtest ping=9 ms"], Stats(subsystems[2]));
        Assert.Equal(["Clients=7", "Guests=0", "Switches=2", "Disconnected=1", "Received=32.0 Kbps", "Sent=40.0 Kbps"], Stats(subsystems[3]));
        Assert.Empty(Stats(subsystems[4]));
        Assert.Contains("GET /api/s/default/stat/health", controller.Requests);
    }

    private static List<string> Stats(JsonElement subsystem) =>
        [.. subsystem.GetProperty("stats").EnumerateArray().Select(s => $"{s.GetProperty("label").GetString()}={s.GetProperty("value").GetString()}")];

    [Fact]
    public async Task A_unifi_os_console_is_detected_and_always_uses_the_default_site()
    {
        var controller = new FakeUnifiController { UnifiOs = true };
        using var factory = Factory(controller);
        await SetUpAsync(factory, site: "x7k2p9");
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-os-user", GroupLevels.User));

        using var response = await user.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel);
        var data = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("default", data.GetProperty("site").GetString());
        Assert.Equal(5, data.GetProperty("subsystems").GetArrayLength());
        Assert.Contains("POST /api/auth/login", controller.Requests);
        Assert.Contains("GET /proxy/network/api/s/default/stat/health", controller.Requests);
        Assert.DoesNotContain(controller.Requests, r => r.Contains("x7k2p9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_gate_answers_409_401_403_and_422_without_calling_the_controller()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory, enabled: false, groupId: GroupLevels.CoAdmin, password: null);
        using var guest = factory.AnonymousClient();
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-plain", GroupLevels.User));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-co", GroupLevels.CoAdmin));

        (await CompatCalls.GetAsync(coAdmin, CompatUrl)).AssertError(HttpStatusCode.Conflict, "homepageUnifiEnabled module is not enabled");
        Assert.Equal(HttpStatusCode.Conflict, (await coAdmin.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel)).StatusCode);

        await factory.UpdateAsync(async db =>
        {
            (await db.HomepageItems.FindAsync([1], Cancel))!.Enabled = true;
            await db.SaveChangesAsync(Cancel);
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel)).StatusCode);
        (await CompatCalls.GetAsync(user, CompatUrl)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        (await CompatCalls.GetAsync(coAdmin, CompatUrl)).AssertError(HttpStatusCode.UnprocessableEntity, "unifiPassword was not supplied");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await coAdmin.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel)).StatusCode);
        Assert.Empty(controller.Requests);
    }

    [Fact]
    public async Task The_compat_route_returns_the_controller_json_privately()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory);
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-compat", GroupLevels.User));

        using var response = await user.GetAsync(new Uri(CompatUrl, UriKind.Relative), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var data = JsonElement.Parse(text).GetProperty("response").GetProperty("data");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true, NoStore: false, MaxAge: null });
        Assert.Equal("ok", data.GetProperty("content").GetProperty("unifi").GetProperty("meta").GetProperty("rc").GetString());
        Assert.Equal(5, data.GetProperty("content").GetProperty("unifi").GetProperty("data").GetArrayLength());
        AssertNoSecrets(text, controller);
        AssertNoSecrets(string.Join('\n', factory.Logs.Entries.Select(e => e.Message)), controller);
    }

    [Fact]
    public async Task Wrong_credentials_and_an_unreachable_controller_are_reported()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory, password: "not-the-password");
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-wrong", GroupLevels.User));

        (await CompatCalls.GetAsync(user, CompatUrl)).AssertError(HttpStatusCode.Conflict, "Unifi response error - Check Credentials");
        using var card = await user.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel);
        Assert.Equal("The controller refused the user name or password.", JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel)).GetProperty("problem").GetString());
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel)).GetProperty("failure").GetString());

        controller.Down = true;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(UnifiSettings.PasswordSecret, FakeUnifiController.Password, Cancel);
        }

        (await CompatCalls.GetAsync(user, CompatUrl)).AssertError(HttpStatusCode.InternalServerError, "Unifi connection error");
        Assert.Equal(HttpStatusCode.BadGateway, (await user.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Cross_site_requests_never_reach_the_controller()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory);
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-cross", GroupLevels.User));

        using var compat = new HttpRequestMessage(HttpMethod.Get, new Uri(CompatUrl, UriKind.Relative));
        compat.Headers.Add("Sec-Fetch-Site", "cross-site");
        (await CompatCalls.SendAsync(user, compat)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {CompatUrl}");
        using var card = new HttpRequestMessage(HttpMethod.Get, new Uri(DataUrl, UriKind.Relative));
        card.Headers.Add("Sec-Fetch-Site", "same-site");
        card.Headers.Add(HomePort.Web.Homepage.HomepageEndpoints.RequestHeader, "1");
        using var response = await user.SendAsync(card, Cancel);

        Assert.Equal(0, JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("subsystems").GetArrayLength());
        Assert.Empty(controller.Requests);
    }

    [Fact]
    public async Task The_connection_tests_need_a_co_admin_and_work_while_the_card_is_off()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory, enabled: false);
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-test-user", GroupLevels.User));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-test-co", GroupLevels.CoAdmin));

        (await CompatCalls.PostAsync(user, "/api/v2/test/unifi", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi", new { })).AssertSuccess(UnifiCompat.TestSucceeded);
        var sites = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi/site", new { });
        sites.AssertSuccess(null);
        Assert.Equal("x7k2p9", sites.Data.GetProperty("data")[1].GetProperty("name").GetString());
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/test/unifi", UriKind.Relative)) { Content = new StringContent("{}") };
        crossOrigin.Headers.Add("Origin", "https://elsewhere.test");
        (await CompatCalls.SendAsync(coAdmin, crossOrigin)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/test/unifi");

        controller.UnifiOs = true;
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi/site", new { })).AssertError(HttpStatusCode.InternalServerError, "Unifi OS does not support Multi Site");
        Assert.Equal(3, controller.Logins);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("duplicate")]
    public async Task A_broken_health_body_is_a_failed_request_that_is_cached(string body)
    {
        await using var server = await BrokenUnifiServer.StartAsync(body);
        using var factory = new HomePortFactory();
        await SetUpAsync(factory, url: server.Url);
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-broken", GroupLevels.CoAdmin));

        var compat = await CompatCalls.GetAsync(coAdmin, CompatUrl);
        using var card = await coAdmin.GetHomepageDataAsync(new Uri(DataUrl, UriKind.Relative), Cancel);
        var test = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi", new { });

        compat.AssertError(HttpStatusCode.Conflict, "Unifi response error");
        test.AssertError(HttpStatusCode.Conflict, "Unifi response error");
        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.Equal(UnifiConnect.Describe(UnifiOutcome.RequestFailed), JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel)).GetProperty("problem").GetString());
        Assert.Equal(HomepageCardFailure.Unavailable, JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel)).GetProperty("failure").GetString());
        // The card's load reused the compat route's cached failure; only the (uncached) test called again.
        Assert.Equal(2, server.HealthCalls);
        // A card that shows a problem is a failed load on the admin Overview, not a good one.
        Assert.True(factory.Services.GetRequiredService<WidgetHealth>().Snapshot()["unifi"].Failing);
    }

    [Fact]
    public async Task A_controller_that_stalls_after_the_headers_fails_within_the_timeout_and_frees_the_controller()
    {
        await using var server = await BrokenUnifiServer.StartAsync("stall");
        var services = new ServiceCollection();
        services.AddIntegrationClient(UnifiConnect.ClientName);
        await using var provider = services.BuildServiceProvider();
        // Long enough that a busy machine still signs in well within it; the stalled body can only end by it.
        var controller = IntegrationServer.Create(server.Url, timeout: TimeSpan.FromSeconds(5))!;
        var client = provider.GetRequiredService<IntegrationClients>().Create<UnifiClient>(UnifiConnect.ClientName, controller);
        var connections = new UnifiConnections(TimeProvider.System);
        var credentials = new UnifiCredentials(FakeUnifiController.Username, FakeUnifiController.Password);

        // The guards only turn a hang into a failure.
        var first = await connections.GetHealthAsync(client, controller, credentials, "default", fresh: false, Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        // The controller is free again: the next call gets the cached failure instead of waiting for the first.
        var second = await connections.GetHealthAsync(client, controller, credentials, "default", fresh: false, Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);

        // It reached the stalled body and gave up on it: the controller saw the request closed, not answered.
        Assert.True(server.Stalled.Task.IsCompleted);
        await server.StallAborted.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        Assert.Equal(UnifiOutcome.Unreachable, first.Outcome);
        Assert.Equal(UnifiOutcome.Unreachable, second.Outcome);
        Assert.Equal(1, server.HealthCalls);
    }

    [Fact]
    public async Task Sessions_are_reused_renewed_after_a_401_and_bounded()
    {
        var controller = new FakeUnifiController();
        var time = new ManualTime();
        var connections = new UnifiConnections(time);
        var client = FakeUnifiController.Client(controller);
        var server = IntegrationServer.Create("https://unifi.test:8443", disableCertCheck: true)!;
        var credentials = new UnifiCredentials(FakeUnifiController.Username, FakeUnifiController.Password);
        Task<UnifiResult> Health(bool fresh = false, UnifiCredentials? other = null) =>
            connections.GetHealthAsync(client, server, other ?? credentials, "default", fresh, Cancel);

        Assert.Equal(UnifiOutcome.Ok, (await Health()).Outcome);
        Assert.Equal(UnifiOutcome.Ok, (await Health()).Outcome);
        Assert.Equal((1, 1), (controller.Logins, controller.HealthCalls));

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(UnifiOutcome.Ok, (await Health()).Outcome);
        Assert.Equal((1, 2), (controller.Logins, controller.HealthCalls));

        controller.ForgetSessions();
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(UnifiOutcome.Ok, (await Health()).Outcome);
        Assert.Equal((2, 3), (controller.Logins, controller.HealthCalls));

        Assert.Equal(UnifiOutcome.Ok, (await Health(fresh: true)).Outcome);
        Assert.Equal((3, 4), (controller.Logins, controller.HealthCalls));

        Assert.Equal(UnifiOutcome.CredentialsRejected, (await Health(other: credentials with { Password = "wrong" })).Outcome);
        Assert.Equal(4, controller.HealthCalls);
        for (var i = 0; i < 6; i++)
        {
            await Health(other: credentials with { Password = $"other-{i}" });
        }

        Assert.Equal(UnifiConnections.MaxControllers, connections.Count);
        controller.Down = true;
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(UnifiOutcome.Unreachable, (await Health()).Outcome);
    }

    [Theory]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(false, false, false, true, true)]
    [InlineData(false, true, true, false, true)]
    [InlineData(false, false, true, false, true)]
    public void Only_a_less_strict_certificate_check_counts_as_weaker(bool disableBefore, bool customBefore, bool disableAfter, bool customAfter, bool weakens) =>
        Assert.Equal(weakens, CertificateCheck.Weakens((disableBefore, customBefore), (disableAfter, customAfter)));

    [Fact]
    public async Task Turning_the_uploaded_ca_on_after_no_check_keeps_the_password()
    {
        using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var settings = new SettingsStore(db, TimeProvider.System);
        var secrets = new SecretStore(db, scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), TimeProvider.System, scope.ServiceProvider.GetRequiredService<SecretFileRule>(), NullLogger<SecretStore>.Instance);
        var noCheck = new UnifiForm("https://unifi.test:8443", "hp-viewer", "first-pass", "default", DisableCertCheck: true, UseCustomCertificate: false);
        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, noCheck, Cancel));

        var customCa = noCheck with { Password = SecretStore.Masked, DisableCertCheck = false, UseCustomCertificate = true };
        Assert.Equal("first-pass", (await UnifiRules.ForTestAsync(db, settings, secrets, customCa, Cancel)).Password);
        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, customCa, Cancel));

        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.SaveAsync(scope.ServiceProvider, admin, customCa with { DisableCertCheck = true }, Cancel))?.Message);
        Assert.Equal("first-pass", await secrets.GetAsync(UnifiSettings.PasswordSecret, Cancel));
    }

    [Fact]
    public async Task Saving_keeps_the_password_out_of_the_settings_and_asks_for_it_again_for_a_new_address()
    {
        using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var settings = new SettingsStore(db, TimeProvider.System);
        var secrets = new SecretStore(db, scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), TimeProvider.System, scope.ServiceProvider.GetRequiredService<SecretFileRule>(), NullLogger<SecretStore>.Instance);
        await settings.SaveAsync(UnifiSettings.Section, new { refreshMs = 15_000 }, Cancel);
        var form = new UnifiForm(" https://unifi.test:8443 ", "hp-viewer", "first-pass", "default", DisableCertCheck: false, UseCustomCertificate: false);

        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, form, Cancel));
        var json = await factory.QueryAsync(db => Task.FromResult(db.Settings.Single(s => s.Name == UnifiSettings.Section).Json));
        Assert.DoesNotContain("first-pass", json, StringComparison.Ordinal);
        Assert.Contains("\"refreshMs\":15000", json, StringComparison.Ordinal);
        Assert.Equal("first-pass", await secrets.GetAsync(UnifiSettings.PasswordSecret, Cancel));
        Assert.Equal("https://unifi.test:8443", (await settings.GetAsync<UnifiSettings>(UnifiSettings.Section, Cancel)).Url);

        var kept = form with { Password = SecretStore.Masked, SiteName = "x7k2p9" };
        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, kept, Cancel));
        Assert.Equal("first-pass", (await UnifiRules.ForTestAsync(db, settings, secrets, kept, Cancel)).Password);

        var elsewhere = kept with { Url = "https://collector.example" };
        var weaker = kept with { DisableCertCheck = true };
        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.SaveAsync(scope.ServiceProvider, admin, elsewhere, Cancel))?.Message);
        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.SaveAsync(scope.ServiceProvider, admin, weaker, Cancel))?.Message);
        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.ForTestAsync(db, settings, secrets, elsewhere, Cancel)).Error?.Message);
        Assert.Equal("https://unifi.test:8443", (await settings.GetAsync<UnifiSettings>(UnifiSettings.Section, Cancel)).Url);
        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.SaveAsync(scope.ServiceProvider, admin, elsewhere with { Password = null }, Cancel))?.Message);
        Assert.Equal(UnifiRules.PasswordAgainMessage, (await UnifiRules.ForTestAsync(db, settings, secrets, elsewhere with { Password = null }, Cancel)).Error?.Message);
        Assert.Equal("first-pass", (await UnifiRules.ForTestAsync(db, settings, secrets, kept with { Password = null }, Cancel)).Password);
        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, elsewhere with { Password = "second-pass" }, Cancel));
        Assert.Equal("second-pass", await secrets.GetAsync(UnifiSettings.PasswordSecret, Cancel));

        Assert.NotNull(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, kept with { SiteName = "../other" }, Cancel));
        Assert.NotNull(await UnifiRules.SaveAsync(scope.ServiceProvider, admin, kept with { Url = "ftp://unifi.test" }, Cancel));
    }

    [Fact]
    public async Task Co_admins_change_the_site_but_not_the_controller_or_the_password()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory, site: "default");
        var coAdmin = await CallerAsync(factory, GroupLevels.CoAdmin);
        await using var scope = factory.Services.CreateAsyncScope();
        var attempt = new UnifiForm("https://collector.example", "other", "stolen-synthetic", "x7k2p9", DisableCertCheck: true, UseCustomCertificate: true);

        Assert.Null(await UnifiRules.SaveAsync(scope.ServiceProvider, coAdmin, attempt, Cancel));
        var (_, _, testError) = await UnifiRules.ForPageAsync(scope.ServiceProvider, coAdmin, attempt, findSites: false, Cancel);
        // Finding sites is open to co-admins, but only with the saved controller and password.
        var (sites, password, sitesError) = await UnifiRules.ForPageAsync(scope.ServiceProvider, coAdmin, attempt, findSites: true, Cancel);

        var saved = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<UnifiSettings>(UnifiSettings.Section, Cancel);
        Assert.Equal(("https://unifi.test:8443", FakeUnifiController.Username, false, "x7k2p9"), (saved.Url, saved.Username, saved.UseCustomCertificate, saved.SiteName));
        Assert.Equal(FakeUnifiController.Password, await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(UnifiSettings.PasswordSecret, Cancel));
        Assert.Equal(UnifiRules.OnlyAdminsTest, testError?.Message);
        Assert.Null(sitesError);
        Assert.Equal(("https://unifi.test:8443", FakeUnifiController.Password), (sites!.Url, password));
    }

    [Fact]
    public async Task The_settings_page_is_for_co_admins_and_never_shows_the_password()
    {
        var controller = new FakeUnifiController();
        using var factory = Factory(controller);
        await SetUpAsync(factory);
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-page-co", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-page-user", GroupLevels.User));

        using var allowed = await coAdmin.GetAsync(new Uri("/admin/homepage/unifi", UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri("/admin/homepage/unifi", UriKind.Relative), Cancel);
        var html = await allowed.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Skip the certificate check", html, StringComparison.Ordinal);
        Assert.Contains("Only admins can change the controller", html, StringComparison.Ordinal);
        Assert.Contains("The certificate check is off", html, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeUnifiController.Password, html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == "/admin/homepage/unifi").Group);

        // The shared transport never verifies an https IPv4 URL, so the warning stays even with the check switched on.
        Assert.Contains("is an IP address", await PageWithAsync(new { url = "https://192.0.2.10", username = "hp-viewer", disableCertCheck = false }), StringComparison.Ordinal);
        var verified = await PageWithAsync(new { url = "https://unifi.example", username = "hp-viewer", disableCertCheck = false });
        Assert.DoesNotContain("could read the password", verified, StringComparison.Ordinal);

        async Task<string> PageWithAsync(object settings)
        {
            await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(UnifiSettings.Section, settings, Cancel));
            return await coAdmin.GetStringAsync(new Uri("/admin/homepage/unifi", UriKind.Relative), Cancel);
        }
    }

    [Fact]
    public async Task An_answer_without_an_ok_envelope_is_a_failed_request()
    {
        var controller = new FakeUnifiController { HealthOverride = """{"meta":{"rc":"error"},"data":[]}""" };
        using var factory = Factory(controller);
        await SetUpAsync(factory);
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("unifi-envelope", GroupLevels.CoAdmin));

        (await CompatCalls.GetAsync(coAdmin, CompatUrl)).AssertError(HttpStatusCode.Conflict, "Unifi response error");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi", new { })).AssertError(HttpStatusCode.Conflict, "Unifi response error");
        controller.HealthOverride = """{"meta":{"rc":"ok"},"data":{}}""";
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi", new { })).AssertError(HttpStatusCode.Conflict, "Unifi response error");
        controller.HealthOverride = null;
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/unifi", new { })).AssertSuccess(UnifiCompat.TestSucceeded);
    }

    [Fact]
    public async Task Connection_tests_wait_their_turn_and_busy_controllers_are_never_dropped()
    {
        var controller = new FakeUnifiController { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var connections = new UnifiConnections(TimeProvider.System);
        var client = FakeUnifiController.Client(controller);
        var credentials = new UnifiCredentials(FakeUnifiController.Username, FakeUnifiController.Password);
        Task<UnifiResult> Health(int controllerNumber, bool fresh = false) =>
            connections.GetHealthAsync(client, IntegrationServer.Create($"https://unifi-{controllerNumber}.test", disableCertCheck: true)!, credentials, "default", fresh, Cancel);

        var busy = Enumerable.Range(0, UnifiConnections.MaxControllers).Select(i => Health(i)).ToList();
        // Every slot is taken before the next controller asks (the guard only turns a hang into a failure).
        using (var guard = CancellationTokenSource.CreateLinkedTokenSource(Cancel))
        {
            guard.CancelAfter(TimeSpan.FromMinutes(2));
            while (controller.HealthCalls < UnifiConnections.MaxControllers)
            {
                await Task.Delay(10, guard.Token);
            }
        }

        var test = Health(0, fresh: true);
        var refused = await Health(9);
        await Task.Delay(50, Cancel);

        Assert.Equal(UnifiOutcome.RequestFailed, refused.Outcome);
        Assert.False(test.IsCompleted);
        Assert.Equal(UnifiConnections.MaxControllers, controller.Logins);

        controller.Hold.SetResult();
        Assert.All(await Task.WhenAll(busy), result => Assert.Equal(UnifiOutcome.Ok, result.Outcome));
        Assert.Equal(UnifiOutcome.Ok, (await test).Outcome);
        Assert.Equal(UnifiConnections.MaxControllers + 1, controller.Logins);
        // With nothing running, a new controller takes the least recently used slot.
        Assert.Equal(UnifiOutcome.Ok, (await Health(9)).Outcome);
        Assert.Equal(UnifiConnections.MaxControllers, connections.Count);
    }

    [Fact]
    public async Task The_site_picker_offers_each_sites_short_name()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime, NoJavaScript>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        UnifiSite[] sites = [new("default", "Default"), new("x7k2p9", "Cabin")];

        // The list itself only renders in the browser, but the closed select shows the item whose value matches the
        // selected site, so the label proves each item's value is the site's short name.
        foreach (var (value, label) in new[] { ("x7k2p9", "Cabin (x7k2p9)"), ("default", "Default (default)") })
        {
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Sites"] = sites, ["Value"] = value });
                return (await renderer.RenderComponentAsync<UnifiSitePicker>(parameters)).ToHtmlString();
            });

            Assert.Contains($"value=\"{value}\"", html, StringComparison.Ordinal);
            Assert.Contains($">{label}</div>", html, StringComparison.Ordinal);
        }
    }

    /// <summary>Static rendering has no browser; MudBlazor's services only need something to resolve.</summary>
    private sealed class NoJavaScript : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
