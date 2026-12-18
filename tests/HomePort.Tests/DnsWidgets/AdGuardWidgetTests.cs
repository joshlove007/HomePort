using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.AdGuard;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.AdGuard;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.DnsWidgets;

public sealed class AdGuardWidgetTests : IDisposable
{
    private const string StatsPath = "/api/v2/homepage/adguard/stats";
    private const string DataPath = "/homepage/data/adguard";
    private const string TestPath = "/api/v2/test/adguard";

    private readonly FakeAdGuard _adguard = new();
    private readonly HomePortFactory _factory;

    public AdGuardWidgetTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(AdGuardSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _adguard);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _adguard.Dispose();
    }

    private static AdGuardSettings Settings(Action<AdGuardSettings>? change = null)
    {
        var settings = new AdGuardSettings { Url = FakeAdGuard.BaseUrl, Username = FakeAdGuard.Username };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(AdGuardSettings? settings = null, string? password = FakeAdGuard.Password, bool enabled = true, int groupId = GroupLevels.User)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (!await db.HomepageItems.AnyAsync(i => i.Type == AdGuardWidget.TypeId, Cancel))
        {
            db.HomepageItems.Add(new HomepageItem { Type = AdGuardWidget.TypeId, Enabled = enabled, Order = 42, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
        }

        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(AdGuardSettings.Section, settings ?? Settings(), Cancel);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().ApplyAsync(AdGuardSettings.PasswordSecret, password ?? string.Empty, Cancel);
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("adguard"), groupId));

    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("adguard-admin"), groupId);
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
        var widget = Assert.Single(HomePort.Web.Homepage.HomepageWidgets.Discover().All, w => w.Type == "adguard");

        Assert.Equal("homepageAdGuardEnabled", widget.EnabledKey);
        Assert.Equal(AdGuardSettings.Section, widget.SettingsSection);
        Assert.Equal("/admin/homepage/adguard", widget.Attribute.SettingsPage);
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order()
    {
        using var guest = _factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, StatsPath)).AssertError(HttpStatusCode.Conflict, "homepageAdGuardEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = " "), groupId: GroupLevels.PowerUser);
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(guest, DataPath)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        (await CompatCalls.GetAsync(power, StatsPath)).AssertError(HttpStatusCode.UnprocessableEntity, "adguardURL was not supplied");
        Assert.Empty(_adguard.Requests);
    }

    [Fact]
    public async Task The_card_shows_what_the_switches_ask_for()
    {
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("20.0%", data.GetProperty("percentText").GetString());
        Assert.True(data.GetProperty("showPercent").GetBoolean());
        Assert.Equal(
            [("DNS queries", "12,345"), ("Blocked by filters", "2,469"), ("Average processing", "12.34 ms")],
            data.GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("label").GetString(), l.GetProperty("value").GetString())));
        Assert.Equal("Filtering on · 51,234 rules", data.GetProperty("filtering").GetString());
        Assert.False(data.GetProperty("showDomains").GetBoolean());
        Assert.Empty(data.GetProperty("topBlocked").EnumerateArray());
        Assert.Empty(data.GetProperty("topQueried").EnumerateArray());
        AssertNoSecrets(body);

        await SetUpAsync(Settings(s => { s.QueriesToggle = false; s.ProcessingToggle = false; s.PercentToggle = false; s.DomainListToggle = true; }));
        data = JsonElement.Parse((await GetAsync(user, DataPath)).Body);

        Assert.False(data.GetProperty("showPercent").GetBoolean());
        Assert.Equal(["Blocked by filters"], data.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("label").GetString()));
        Assert.True(data.GetProperty("showDomains").GetBoolean());
        Assert.Equal(("ads.example", "1,200"), (data.GetProperty("topBlocked")[0].GetProperty("domain").GetString(), data.GetProperty("topBlocked")[0].GetProperty("count").GetString()));
        Assert.Equal("popular.example", data.GetProperty("topQueried")[0].GetProperty("domain").GetString());
    }

    [Fact]
    public async Task The_compat_route_keeps_adguards_names_without_client_addresses()
    {
        await SetUpAsync();
        using var user = await UserAsync();

        using var response = await user.GetAsync(new Uri(StatsPath, UriKind.Relative), Cancel);
        var result = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Contains("private", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Contains("no-cache", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        result.AssertSuccess(null);
        var stats = result.Data.GetProperty("content").GetProperty("stats");
        Assert.Equal(12345, stats.GetProperty("num_dns_queries").GetInt64());
        Assert.Equal(0.01234, stats.GetProperty("avg_processing_time").GetDouble());
        Assert.Equal(1200, stats.GetProperty("top_blocked_domains")[0].GetProperty("ads.example").GetInt64());
        Assert.Equal(51234, result.Data.GetProperty("content").GetProperty("filtering").GetProperty("rules").GetInt64());
        Assert.False(result.Data.GetProperty("options").GetProperty("domainList").GetBoolean());
        Assert.DoesNotContain("192.0.2.55", result.Data.GetRawText(), StringComparison.Ordinal);
        AssertNoSecrets(result.Data.GetRawText());

        var before = _adguard.Requests.Count;
        using var crossSite = new HttpRequestMessage(HttpMethod.Get, new Uri(StatsPath, UriKind.Relative));
        crossSite.Headers.Add("Origin", "https://evil.example");
        (await CompatCalls.SendAsync(user, crossSite)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {StatsPath}");
        Assert.Equal(before, _adguard.Requests.Count);
    }

    [Fact]
    public async Task A_filtering_status_that_cant_be_had_leaves_the_numbers_on_the_card()
    {
        _adguard.FilteringDown = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("20.0%", data.GetProperty("percentText").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("filtering").ValueKind);
        compat.AssertSuccess(null);
        Assert.Equal(JsonValueKind.Null, compat.Data.GetProperty("content").GetProperty("filtering").GetProperty("enabled").ValueKind);

        // A filtering status that never finishes arriving is cut off by the deadline, the numbers stay.
        _adguard.FilteringDown = false;
        _adguard.StallFiltering = true;
        using var http = new HttpClient(_adguard, disposeHandler: false) { BaseAddress = new Uri(FakeAdGuard.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(1) };
        var result = await new AdGuardConnections(TimeProvider.System).GetStatsAsync(
            new AdGuardClient(http), IntegrationServer.Create(FakeAdGuard.BaseUrl)!, new AdGuardCredentials(FakeAdGuard.Username, FakeAdGuard.Password), false, Cancel);

        Assert.Equal(AdGuardOutcome.Ok, result.Outcome);
        Assert.Equal((12345L, (bool?)null), (result.Stats!.Queries, result.Stats.FilteringEnabled));
    }

    [Fact]
    public async Task The_domain_lists_are_hidden_by_a_scoped_rule_the_grid_cant_override()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await SetUpAsync();
        using var user = await UserAsync();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains(".hp-widget-adguard [hidden] { display: none !important; }", page, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-dns-lists\" data-hp-show=\"showDomains\" hidden", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_credentials_are_a_409_and_a_problem_line()
    {
        await SetUpAsync(password: "wrong-synthetic-password");
        using var user = await UserAsync();

        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Conflict, AdGuardCompat.CredentialsErrorMessage);
        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("refused the user name and password", JsonElement.Parse(body).GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        Assert.Single(_adguard.Requests);
    }

    [Fact]
    public async Task Without_a_user_name_no_sign_in_is_sent_and_a_failing_filter_status_is_left_out()
    {
        _adguard.RequireAuth = false;
        _adguard.FilteringFails = true;
        await SetUpAsync(Settings(s => s.Username = string.Empty), password: null);
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, JsonElement.Parse(body).GetProperty("filtering").ValueKind);
    }

    [Fact]
    public async Task An_unreachable_adguard_gives_502_and_500_without_leaking_the_error()
    {
        _adguard.Down = true;
        await SetUpAsync();
        using var user = await UserAsync();

        var (status, body) = await GetAsync(user, DataPath);
        var compat = await CompatCalls.GetAsync(user, StatsPath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, AdGuardCompat.ConnectErrorMessage);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.Logs.Entries, e => e.Message.Contains("leaky-detail", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("""{"num_dns_queries":1,"num_dns_queries":2,"num_blocked_filtering":0}""")]
    [InlineData("""{"num_dns_queries":-5,"num_blocked_filtering":0}""")]
    [InlineData("""{"num_blocked_filtering":3}""")]
    public async Task An_unreadable_answer_is_a_failed_request_not_a_crash(string stats)
    {
        _adguard.RawStats = stats;
        await SetUpAsync();
        using var user = await UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(user, DataPath)).Status);
        (await CompatCalls.GetAsync(user, StatsPath)).AssertError(HttpStatusCode.Conflict, AdGuardCompat.ResponseErrorMessage);
    }

    [Fact]
    public async Task A_refused_sign_in_waits_and_the_cache_stays_bounded()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var connections = new AdGuardConnections(clock);
        using var http = new HttpClient(_adguard, disposeHandler: false) { BaseAddress = new Uri(FakeAdGuard.BaseUrl + "/") };
        var client = new AdGuardClient(http);
        var server = IntegrationServer.Create(FakeAdGuard.BaseUrl)!;
        var wrong = new AdGuardCredentials(FakeAdGuard.Username, "wrong-synthetic");

        Assert.Equal(AdGuardOutcome.CredentialsRejected, (await connections.GetStatsAsync(client, server, wrong, false, Cancel)).Outcome);
        clock.Advance(AdGuardConnections.RefusedLoginPause - TimeSpan.FromSeconds(1));
        Assert.Equal(AdGuardOutcome.CredentialsRejected, (await connections.GetStatsAsync(client, server, wrong, false, Cancel)).Outcome);
        Assert.Single(_adguard.Requests);
        clock.Advance(AdGuardConnections.ResultLifetime);
        await connections.GetStatsAsync(client, server, wrong, false, Cancel);
        Assert.Equal(2, _adguard.Requests.Count);

        foreach (var i in Enumerable.Range(1, AdGuardConnections.MaxEntries + 2))
        {
            await connections.GetStatsAsync(client, server, new AdGuardCredentials($"user{i}", "synthetic"), false, Cancel);
        }

        Assert.Equal(AdGuardConnections.MaxEntries, connections.Count);
    }

    [Fact]
    public async Task Admins_retype_the_password_to_move_it_and_co_admins_only_change_the_card()
    {
        await SetUpAsync();
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);

        Task<HomePort.Web.Admin.AdminError?> SaveAsync(CurrentUser caller, AdGuardSettings settings, string? password = SecretStore.Masked) =>
            InScopeAsync(s => AdGuardAdmin.SaveAsync(s, caller, new AdGuardForm(settings, password), Cancel));

        Assert.Equal(AdGuardAdmin.ReenterPassword, (await SaveAsync(admin, Settings(s => s.Url = "http://elsewhere.test")))?.Message);
        Assert.Equal(AdGuardAdmin.ReenterPassword, (await SaveAsync(admin, Settings(s => s.DisableCertCheck = true)))?.Message);
        Assert.NotNull(await SaveAsync(admin, Settings(s => s.Username = "a:b")));
        Assert.Null(await SaveAsync(admin, Settings(s => s.Url = FakeAdGuard.BaseUrl + "/")));

        Assert.Null(await SaveAsync(coAdmin, Settings(s => { s.Url = "http://attacker.test"; s.Username = "other"; s.DomainListToggle = true; }), "stolen"));
        var stored = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<AdGuardSettings>(AdGuardSettings.Section, Cancel));
        Assert.Equal((FakeAdGuard.BaseUrl + "/", FakeAdGuard.Username, true), (stored.Url, stored.Username, stored.DomainListToggle));
        Assert.Equal(FakeAdGuard.Password, await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(AdGuardSettings.PasswordSecret, Cancel)));

        Task<(bool Ok, string Message)> TestAsync(CurrentUser caller, AdGuardSettings settings, string? password = SecretStore.Masked) =>
            InScopeAsync(s => AdGuardAdmin.TestAsync(s, caller, new AdGuardForm(settings, password), Cancel));
        Assert.Equal((true, "Connected. AdGuard Home answered 12,345 queries and blocked 2,469."), await TestAsync(admin, Settings()));
        Assert.Equal((false, AdGuardAdmin.ReenterPassword), await TestAsync(admin, Settings(s => s.Url = "http://elsewhere.test")));
        Assert.True((await TestAsync(coAdmin, Settings(s => s.Url = "http://attacker.test"), "stolen")).Ok);
        Assert.DoesNotContain(_adguard.Requests, r => r.Contains("attacker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_compat_test_route_is_for_co_admins()
    {
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();
        (await CompatCalls.PostAsync(coAdmin, TestPath, new { })).AssertError(HttpStatusCode.UnprocessableEntity, "AdGuard Home URL is not defined");

        await SetUpAsync(enabled: false);
        (await CompatCalls.PostAsync(user, TestPath, new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, TestPath, new { })).AssertSuccess(AdGuardCompat.TestSucceeded);
    }

    [Fact]
    public async Task The_settings_page_is_for_co_admins_and_never_shows_the_password()
    {
        await SetUpAsync();
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);
        using var user = await UserAsync();

        var (status, page) = await GetAsync(coAdmin, "/admin/homepage/adguard");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("AdGuard Home URL", page, StringComparison.Ordinal);
        AssertNoSecrets(page);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(user, "/admin/homepage/adguard")).Status);
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(FakeAdGuard.Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{FakeAdGuard.Username}:{FakeAdGuard.Password}")), text, StringComparison.Ordinal);
    }
}
