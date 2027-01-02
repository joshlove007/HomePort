using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Tests.Oidc;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Connect;

/// <summary>Connect SHIP (C29) end to end against a SHIP that follows the contract; the names say what §12 asks of a portal.</summary>
public sealed partial class ShipConnectTests : IAsyncDisposable
{
    private const string Portal = "https://homepage.example.test";

    private static readonly Uri Current = new(Portal + "/");

    private readonly FakeShip _ship = new();
    private readonly OidcTestApp _app = new(Portal);

    public ShipConnectTests()
    {
        _app.DockApp = _ship;
        _ship.SignIn = _app.Idp;
        _app.Idp.Others.Add(FakeShip.Origin);
        _app.Ship.Group("Crew", [_app.Ship.Person("anna"), _app.Ship.Person("ben")]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ShipConnect Connect => _app.App.Services.GetRequiredService<ShipConnect>();

    public async ValueTask DisposeAsync()
    {
        _app.Dispose();
        await _ship.DisposeAsync();
    }

    private sealed record Admin(CurrentUser User, HttpClient Browser);

    private async Task<Admin> SignInAsync(int group = GroupLevels.Admin)
    {
        var user = await _app.AddUserAsync("connect-" + Guid.NewGuid().ToString("N")[..8], group);
        var browser = await BrowserAsync(user);
        var session = await _app.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new(new CurrentUser(user.Id, user.Username, group, session), browser);
    }

    private async Task<HttpClient> BrowserAsync(User? user)
    {
        var browser = _app.App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = Current });
        if (user is not null)
        {
            using var response = await browser.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
            response.EnsureSuccessStatusCode();
        }

        return browser;
    }

    private Task<ConnectStart> TryStartAsync(Admin admin, string address = FakeShip.Origin, bool people = true, bool fullApp = true) =>
        Connect.StartAsync(admin.User, Current, new(address, people, fullApp, CookiesAccepted: true), Confirmed.Passed, Ct);

    private async Task<string> StartAsync(Admin admin, bool people = true, bool fullApp = true)
    {
        var start = await TryStartAsync(admin, people: people, fullApp: fullApp);
        Assert.True(start.Url is not null, start.Error?.Message ?? "Nothing to do");
        return start.Url!;
    }

    private static Dictionary<string, string> Query(string url) => QueryHelpers.ParseQuery(new Uri(url).Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    private static async Task<HttpResponseMessage> ReturnAsync(Admin admin, IEnumerable<KeyValuePair<string, string?>> query) =>
        await admin.Browser.GetAsync(new Uri(QueryHelpers.AddQueryString(DockPairing.ReturnPath, query), UriKind.Relative), Ct);

    /// <summary>The browser comes back, and HomePort does its work.</summary>
    private async Task<ShipConnectAttempt> FinishAsync(Admin admin, IEnumerable<KeyValuePair<string, string?>> query)
    {
        using var response = await ReturnAsync(admin, query);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var attempt = Find(admin, response)!;
        await attempt.Work.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return attempt;
    }

    private ShipConnectAttempt? Find(Admin admin, HttpResponseMessage response) =>
        _app.App.Services.GetRequiredService<ShipConnectAttempts>().Find(QueryHelpers.ParseQuery(response.Headers.Location!.OriginalString.Split('?')[1])["attempt"], admin.User);

    private async Task<OidcConfig> ConfigAsync()
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        return await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct);
    }

    private async Task<string?> SecretAsync()
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), Ct);
    }

    private async Task<bool> DockedAsync()
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        return (await DockApps.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).Apps.Values.Any(a => a.Origin == FakeShip.Origin);
    }

    private Task<List<AuditEntry>> AuditAsync() => _app.WithDbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("oidc.connect")).ToListAsync(Ct));

    private async Task NothingSavedAsync()
    {
        Assert.False((await ConfigAsync()).GetProvider(OidcPresets.Ship).Enabled);
        Assert.True(string.IsNullOrEmpty(await SecretAsync()));
    }

    [Fact]
    public async Task One_approval_docks_turns_sign_in_on_and_reads_the_people()
    {
        var admin = await SignInAsync();
        var url = await StartAsync(admin);
        var asked = Query(url);

        Assert.StartsWith(FakeShip.Origin + "/connect/dock?", url, StringComparison.Ordinal);
        Assert.Equal(("1", "sign-in people", "1"), (asked["connect_version"], asked["connect_want"], asked["fullApp"]));
        Assert.Matches("^[A-Za-z0-9_-]{43}$", asked["connect_challenge"]);
        Assert.Equal(("/api/v2/oidc/ship/callback", "/signed-out", "/api/v2/oidc/ship/backchannel-logout"), (asked["connect_callback"], asked["connect_signed_out"], asked["connect_logout"]));
        Assert.Equal("/tab/Fake%20SHIP", asked["host_tab"]);

        var attempt = await FinishAsync(admin, _ship.Allow(url));

        Assert.All(Enum.GetValues<ConnectPart>(), part => Assert.True(attempt[part].State == ConnectState.Done, $"{part}: {attempt[part]}"));
        Assert.Contains("2 people and 1 group", attempt[ConnectPart.People].Message, StringComparison.Ordinal);
        Assert.True(attempt.FullApp);
        var provider = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
        Assert.True((await ConfigAsync()).Global.Enabled && provider.Enabled);
        Assert.Equal((FakeShip.ClientId, FakeShip.Origin + "/.well-known/openid-configuration"), (provider.ClientId, provider.DiscoveryUrl));
        Assert.Equal(Assert.Single(_ship.Secrets), await SecretAsync());
        Assert.True(await DockedAsync());
        // Following SHIP's people is a click of its own.
        await using var scope = _app.App.Services.CreateAsyncScope();
        Assert.False((await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct)).On);
        // Nothing of it is left to use, and all of it works now.
        Assert.Equal((null, null, null), (attempt.Code, attempt.Verifier, attempt.Registration));
        Assert.Contains("single sign-on with it is on, and HomePort can read its people", (await TryStartAsync(admin)).Nothing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_code_leaves_the_address_bar_and_no_secret_is_logged_or_audited()
    {
        var admin = await SignInAsync();
        var url = await StartAsync(admin);
        var back = _ship.Allow(url);

        using var response = await ReturnAsync(admin, back);

        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Matches(@"^/admin/connect/ship\?attempt=[A-Za-z0-9_-]{22}$", response.Headers.Location!.OriginalString);
        var attempt = Find(admin, response)!;
        await attempt.Work;
        using var page = await admin.Browser.GetAsync(response.Headers.Location, Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("data-hp-connect-state=\"Done\"", html, StringComparison.Ordinal);

        var verifier = System.Text.Json.JsonElement.Parse(_ship.Exchanges.Single()).GetProperty("verifier").GetString()!;
        var seen = string.Join('\n', _app.Logs.Entries.Select(e => e.Message)) + html + string.Join('\n', (await _app.WithDbAsync(db => db.AuditLog.AsNoTracking().ToListAsync(Ct))).Select(a => a.Detail)) +
            attempt + attempt.Return;
        Assert.All([back["connect_code"]!, verifier, Query(url)["connect_challenge"], _ship.Secrets.Single()], value => Assert.DoesNotContain(value, seen, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_return_twice_sends_the_code_once()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));

        var responses = await Task.WhenAll(ReturnAsync(admin, back), ReturnAsync(admin, back));
        var attempt = Find(admin, responses[0])!;
        await attempt.Work;
        Connect.Run(attempt);
        await attempt.Work;

        Assert.Same(attempt, Find(admin, responses[1]));
        Assert.Single(_ship.Exchanges);
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
    }

    [Theory]
    [InlineData("https://evil.example.test")]
    [InlineData("https://ship.example.test/")]
    [InlineData("https://SHIP.example.test")]
    [InlineData(null)]
    public async Task An_answer_naming_another_ship_gets_nothing_and_ends_docking_too(string? issuer)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        if (issuer is null)
        {
            back.Remove("connect_issuer");
        }
        else
        {
            back["connect_issuer"] = issuer;
        }

        var attempt = await FinishAsync(admin, back);

        Assert.Contains("another SHIP", attempt.Ended, StringComparison.Ordinal);
        Assert.Empty(_ship.Exchanges);
        Assert.False(await DockedAsync());
        await NothingSavedAsync();
        Assert.Contains(await AuditAsync(), a => a.Action == ShipConnect.OtherShipAction);
    }

    [Fact]
    public async Task An_issuer_sent_twice_is_refused_too()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin)).ToList();
        back.Add(new("connect_issuer", FakeShip.Origin));

        Assert.NotNull((await FinishAsync(admin, back)).Ended);
        Assert.Empty(_ship.Exchanges);
    }

    [Fact]
    public async Task Another_admin_or_session_cant_use_a_return()
    {
        var admin = await SignInAsync();
        var other = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        using var anonymous = await BrowserAsync(null);

        foreach (var browser in new[] { other.Browser, anonymous })
        {
            using var response = await ReturnAsync(other with { Browser = browser }, back);
            var target = response.Headers.Location!.OriginalString;
            Assert.StartsWith(DockPairing.ReturnPath + "?", target, StringComparison.Ordinal);
            Assert.DoesNotContain("connect_", target, StringComparison.Ordinal);
        }

        Assert.Empty(_ship.Exchanges);
        // The one who started it still can.
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, back))[ConnectPart.SignIn].State);
    }

    [Fact]
    public async Task Only_an_admin_on_the_same_https_site_starts_it()
    {
        Assert.NotNull((await TryStartAsync(await SignInAsync(GroupLevels.CoAdmin))).Error);
        var admin = await SignInAsync();
        foreach (var address in new[] { "http://ship.example.test", "https://ship.other.test", "https://ship.example.test/admin", "https://a@ship.example.test", Portal, "" })
        {
            Assert.NotNull((await TryStartAsync(admin, address)).Error);
        }

        // Opened at another address than the public one, SHIP would send the browser elsewhere.
        Assert.NotNull((await Connect.StartAsync(admin.User, new Uri("https://other.example.test/"), new(FakeShip.Origin, true, true, true), Confirmed.Passed, Ct)).Error);
        Assert.Empty(_ship.App.Requests);
    }

    [Fact]
    public async Task Starting_asks_to_confirm_before_ship_is_contacted()
    {
        var admin = await SignInAsync();

        var start = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true), new Confirmation(null), Ct);

        Assert.NotNull(start.Error?.Ask);
        Assert.Empty(_ship.App.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("[2]")]
    [InlineData("1")]
    [InlineData("[\"1\"]")]
    public async Task A_ship_that_doesnt_list_version_1_is_refused_and_the_exchange_is_never_tried(string? versions)
    {
        _ship.Versions = versions;
        var admin = await SignInAsync();

        Assert.Equal(ShipConnect.NotSupported, (await TryStartAsync(admin)).Error?.Message);
        Assert.Empty(await AuditAsync());
        Assert.Equal(0, _ship.Calls);
    }

    [Fact]
    public async Task A_new_ship_without_an_issuer_is_offered_it()
    {
        // No discovery document yet: only the manifest decides.
        _app.Idp.DiscoveryDown = true;

        Assert.Contains("connect_challenge", await StartAsync(await SignInAsync()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_app_isnt_connected_even_when_it_says_it_can_be(bool dockOnly)
    {
        var admin = await SignInAsync();
        _ship.App.Manifest = _ship.App.Manifest.Replace(ShipConnect.ShipAppId, "com.example.other", StringComparison.Ordinal);

        var start = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, CookiesAccepted: true, DockOnly: dockOnly), Confirmed.Passed, Ct);

        Assert.Equal((null, false), (start.Url, start.CanDock));
        Assert.Contains("isn't a SHIP", start.Error?.Message, StringComparison.Ordinal);
        Assert.Empty(await AuditAsync());
        Assert.Equal(0, _ship.Calls);
        await NothingSavedAsync();
        Assert.False(await DockedAsync());
    }

    [Fact]
    public async Task Without_the_flag_only_docking_is_left_and_without_a_good_manifest_nothing()
    {
        var admin = await SignInAsync();
        _ship.Versions = null;
        Assert.True((await TryStartAsync(admin)).CanDock);
        var request = new ConnectRequest(FakeShip.Origin, true, true, CookiesAccepted: true, DockOnly: true);
        var start = await Connect.StartAsync(admin.User, Current, request, Confirmed.Passed, Ct);
        Assert.DoesNotContain("connect_", start.Url!, StringComparison.Ordinal);
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, _ship.Allow(start.Url!)))[ConnectPart.Docking].State);
        await NothingSavedAsync();

        // Docked by now, and nothing about sign-in, which is off.
        var again = await TryStartAsync(admin);
        Assert.Equal((ShipConnect.NotSupportedDocked, false), (again.Error?.Message, again.CanDock));
        var nothing = (await Connect.StartAsync(admin.User, Current, request, Confirmed.Passed, Ct)).Nothing!;
        Assert.Contains("docked already", nothing, StringComparison.Ordinal);
        Assert.DoesNotContain("sign", nothing, StringComparison.Ordinal);

        _ship.App.Manifest = "{}";
        foreach (var dockOnly in new[] { true, false })
        {
            start = await Connect.StartAsync(admin.User, Current, request with { DockOnly = dockOnly }, Confirmed.Passed, Ct);
            Assert.Equal((null, false), (start.Url, start.CanDock));
            Assert.NotNull(start.Error);
        }
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("no-broker")]
    [InlineData("other-site")]
    [InlineData("wrong-address")]
    [InlineData("unsupported")]
    [InlineData("error")]
    [InlineData("something-new")]
    [InlineData(null)]
    public async Task Without_sign_in_it_still_docks(string? result)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin), result ?? "declined");
        if (result is null)
        {
            back.Remove("connect_result");
        }

        var attempt = await FinishAsync(admin, back);

        Assert.Equal(ConnectState.Done, attempt[ConnectPart.Docking].State);
        Assert.Contains(attempt[ConnectPart.SignIn].State, new[] { ConnectState.LeftOut, ConnectState.Problem });
        Assert.Empty(_ship.Exchanges);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task Allowed_without_a_code_is_an_error_and_a_denied_one_changes_nothing()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        back.Remove("connect_code");
        Assert.Equal(ConnectNext.NewAllow, (await FinishAsync(admin, back))[ConnectPart.SignIn].Next);

        var second = await FinishAsync(admin, new Dictionary<string, string?> { ["state"] = Query(await StartAsync(admin))["state"], ["result"] = "denied" });

        Assert.NotNull(second.Ended);
        Assert.Empty(_ship.Exchanges);
        await NothingSavedAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    public async Task A_busy_ship_gets_the_same_code_again(HttpStatusCode status, string error)
    {
        _ship.Instead = before => before == 0 ? FakeShip.Error(status, error, retryAfter: 1) : null;
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
        Assert.Equal(2, _ship.Exchanges.Count);
        Assert.Equal(_ship.Exchanges[0], _ship.Exchanges[1]);
    }

    [Fact]
    public async Task A_ship_that_wasnt_reached_gets_it_again_but_not_after_two_minutes()
    {
        var calls = 0;
        _ship.Instead = _ => ++calls == 1 ? throw new HttpRequestException("No connection.") : null;
        var admin = await SignInAsync();
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, _ship.Allow(await StartAsync(admin))))[ConnectPart.SignIn].State);
        Assert.Single(_ship.Exchanges);
    }

    [Fact]
    public async Task After_two_minutes_only_a_new_allow_helps()
    {
        _ship.Instead = _ =>
        {
            _app.Time.Offset += TimeSpan.FromMinutes(2);
            throw new HttpRequestException("No connection.");
        };
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal((ConnectState.Problem, ConnectNext.NewAllow), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.Docking].State);
        Assert.Contains(await AuditAsync(), a => a.Action == ShipConnect.ExpiredAction);
        await NothingSavedAsync();
    }

    [Theory]
    [InlineData(503, """{"error":"temporarily_unavailable","more":1}""", true)]
    [InlineData(503, """{"error":"rate_limited"}""", false)]
    [InlineData(429, """{"error":{"is":"rate_limited"}}""", false)]
    [InlineData(429, """["rate_limited"]""", false)]
    public async Task Ships_own_body_is_the_right_error_whatever_else_it_says(int status, string body, bool again)
    {
        _ship.Instead = before => before > 0 ? null
            : new((HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Headers = { RetryAfter = new(TimeSpan.FromSeconds(1)) } };
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal(again ? ConnectState.Done : ConnectState.Problem, attempt[ConnectPart.SignIn].State);
        Assert.Equal(again ? 2 : 1, _ship.Exchanges.Count);
    }

    public static TheoryData<int, string?> Spent => new()
    {
        { 400, "invalid_grant" }, { 409, "changed" }, { 400, "invalid_request" }, { 400, "unsupported_version" },
        { 404, null }, { 500, null }, { 502, null }, { 503, null }, { 503, "something_else" }, { 429, null }, { 302, null }, { 204, null },
    };

    [Theory]
    [MemberData(nameof(Spent))]
    public async Task Any_other_answer_spends_the_code(int status, string? error)
    {
        _ship.Instead = _ => error is null
            ? new((HttpStatusCode)status) { Content = new StringContent("<p>A proxy's page</p>"), Headers = { Location = new Uri("https://elsewhere.example.test/") } }
            : FakeShip.Error((HttpStatusCode)status, error);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        Connect.Run(attempt);
        await attempt.Work;

        Assert.Equal((ConnectState.Problem, ConnectNext.NewAllow), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Single(_ship.Exchanges);
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.Docking].State);
        await NothingSavedAsync();
        Assert.DoesNotContain(await AuditAsync(), a => a.Action == ShipConnect.ReusedAction);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approval_used_before_ends_docking_too(bool people)
    {
        var pairing = _app.App.Services.GetRequiredService<HomePort.Web.Dock.DockPairing>();
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin, people: people));
        var begun = new List<bool>();
        // SHIP allowed docking already, and it waits for the final answer. The first one is no answer yet.
        _ship.Instead = before =>
        {
            begun.Add(pairing.Knows(back["state"]) && !DockedAsync().GetAwaiter().GetResult());
            return before == 0 ? FakeShip.Error(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable", retryAfter: 1) : FakeShip.Error(HttpStatusCode.BadRequest, "already_used");
        };

        var attempt = await FinishAsync(admin, back);
        Connect.Run(attempt);
        await attempt.Work;

        Assert.Equal([true, true], begun);
        Assert.Contains("HomePort connected nothing", attempt.Ended, StringComparison.Ordinal);
        Assert.DoesNotContain("tab you had before", attempt.Ended, StringComparison.Ordinal);
        Assert.Equal(ConnectState.Problem, attempt[ConnectPart.SignIn].State);
        Assert.Equal(2, _ship.Exchanges.Count);
        Assert.Equal((false, false), (await DockedAsync(), pairing.Knows(back["state"])));
        Assert.Equal(0, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct)));
        await NothingSavedAsync();
        Assert.Equal(admin.User.Id, Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.ReusedAction).UserId);
    }

    [Fact]
    public async Task An_approval_used_before_leaves_the_tab_that_was_docked()
    {
        var admin = await SignInAsync();
        var alone = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, CookiesAccepted: true, DockOnly: true), Confirmed.Passed, Ct);
        await FinishAsync(admin, _ship.Allow(alone.Url!));
        var tab = await _app.WithDbAsync(db => db.Tabs.AsNoTracking().SingleAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct));
        // What it may do in HomePort too.
        Task<string> DockAsync() => _app.WithDbAsync(async db => System.Text.Json.JsonSerializer.Serialize((await DockApps.LoadAsync(new SettingsStore(db, TimeProvider.System), Ct)).Apps));
        var dock = await DockAsync();
        _ship.Instead = _ => FakeShip.Error(HttpStatusCode.BadRequest, "already_used");

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Contains("The SHIP tab you had before stays", attempt.Ended, StringComparison.Ordinal);
        Assert.Equal(dock, await DockAsync());
        Assert.Equal((tab.Id, tab.Name, tab.Url), await _app.WithDbAsync(db => db.Tabs.AsNoTracking().Where(t => t.Url!.StartsWith(FakeShip.Origin)).Select(t => new ValueTuple<int, string, string?>(t.Id, t.Name, t.Url)).SingleAsync(Ct)));
        await NothingSavedAsync();
    }

    [Fact]
    public async Task A_lost_answer_isnt_asked_for_again()
    {
        _ship.LoseAnswer = true;
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal(ConnectNext.NewAllow, attempt[ConnectPart.SignIn].Next);
        Assert.Single(_ship.Exchanges);
        // That's final too, so docking goes on.
        Assert.True(await DockedAsync());
        await NothingSavedAsync();
    }

    [Fact]
    public async Task A_restart_while_ship_is_asked_leaves_nothing_half_saved()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        var (asked, goOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        _ship.During = () =>
        {
            asked.SetResult();
            return goOn.Task;
        };
        using var response = await ReturnAsync(admin, back);
        var page = response.Headers.Location!;
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        try
        {
            Assert.False(await DockedAsync());
            Assert.Equal(0, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct)));
            await NothingSavedAsync();

            // The same data, and nothing of what the first one had in memory.
            await using var restarted = _app.App.WithWebHostBuilder(_ => { });
            using var browser = restarted.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = Current });
            using (await browser.GetAsync(new Uri($"/test/signin?user={admin.User.Id}", UriKind.Relative), Ct))
            {
            }

            var html = WebUtility.HtmlDecode(await browser.GetStringAsync(page, Ct));
            Assert.Contains("If HomePort restarted meanwhile, start again below", html, StringComparison.Ordinal);
            Assert.Contains("Start again", html, StringComparison.Ordinal);
            Assert.False(await DockedAsync());
        }
        finally
        {
            goOn.SetResult();
        }

        await Find(admin, response)!.Work.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("issuer")]
    [InlineData("portal")]
    [InlineData("client.redirectUri")]
    [InlineData("client.signedOutUri")]
    [InlineData("client.backChannelLogoutUri")]
    [InlineData("client.id")]
    [InlineData("client.secret")]
    [InlineData("scopes")]
    [InlineData("people")]
    public async Task An_answer_that_doesnt_match_saves_nothing(string part)
    {
        _ship.Change = answer =>
        {
            var client = (Dictionary<string, object?>)answer["client"]!;
            switch (part)
            {
                case "version": answer[part] = 2; break;
                case "scopes": answer[part] = new[] { "openid", "offline_access" }; break;
                case "people": answer[part] = true; break;
                case "client.id" or "client.secret": client.Remove(part[7..]); break;
                case ['c', 'l', 'i', 'e', 'n', 't', '.', ..]: client[part[7..]] += "x"; break;
                default: answer[part] += "/"; break;
            }
        };
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin, people: false)));

        await EndedAsync(attempt, part);
    }

    /// <summary>A mismatch ended all of it: no sign-in, no secret and no tab, and trying again does nothing.</summary>
    private async Task EndedAsync(ShipConnectAttempt attempt, string part)
    {
        Assert.Contains(part == ShipExchange.Unreadable ? "couldn't read all of SHIP's answer" : "SHIP's answer didn't match", attempt.Ended, StringComparison.Ordinal);
        Assert.Equal(ConnectState.Problem, attempt[ConnectPart.SignIn].State);
        Connect.Run(attempt);
        await attempt.Work;
        await NothingSavedAsync();
        Assert.False(await DockedAsync());
        Assert.Equal(0, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct)));
        Assert.Equal($"{FakeShip.Origin}: {part}. Nothing was connected", Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.MismatchAction).Detail);
    }

    [Theory]
    [InlineData("text/html", "{}", "type")]
    [InlineData("text/html", "<p>A proxy's page</p>", "type")]
    [InlineData("application/json", "{\"version\":1,", ShipExchange.Unreadable)]
    [InlineData("application/json", "[]", "type")]
    [InlineData("application/json", "", ShipExchange.Unreadable)]
    public async Task A_complete_200_that_isnt_the_json_it_should_be_ends_it(string type, string body, string part)
    {
        _ship.Instead = _ => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) };

        var admin = await SignInAsync();

        await EndedAsync(await FinishAsync(admin, _ship.Allow(await StartAsync(admin))), part);
    }

    // A member that wouldn't matter is enough, and more so in its name.
    [Theory]
    [InlineData(""" "\ud800": 1, """)]
    [InlineData(""" "more": "\ud800", """)]
    [InlineData(""" "more": [{ "\udc00": 1 }], """)]
    [InlineData(""" "issuer": "https://ship.example.test", """)]
    [InlineData(""" "more": [[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]], """)]
    public async Task A_good_200_with_a_part_that_cant_be_read_ends_it(string member)
    {
        _ship.Rewrite = json => "{" + member + json[1..];
        var admin = await SignInAsync();

        await EndedAsync(await FinishAsync(admin, _ship.Allow(await StartAsync(admin))), ShipExchange.Unreadable);
    }

    [Theory]
    [InlineData("""{"error":"invalid_grant","error":"invalid_grant"}""")]
    [InlineData("""{"error":"invalid_grant","\ud800":1}""")]
    [InlineData("""{"error":"\ud800"}""")]
    [InlineData("""{"error":"invalid_grant","more":[[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]]}""")]
    [InlineData("""{"error":"inval""")]
    [InlineData("""{"more":{"error":"already_used"},"error":1,"error":2}""")]
    [InlineData("")]
    public async Task A_400_in_json_that_cant_be_read_in_full_ends_it(string body)
    {
        _ship.Instead = _ => Json(HttpStatusCode.BadRequest, body);
        var admin = await SignInAsync();

        await EndedAsync(await FinishAsync(admin, _ship.Allow(await StartAsync(admin))), ShipExchange.Unreadable);
        Assert.Single(_ship.Exchanges);
    }

    [Theory]
    [InlineData("""{"error":"already_used","error":"invalid_grant"}""")]
    [InlineData("""{"error":"invalid_grant","error":"already_used"}""")]
    [InlineData("""{"\ud800":1,"error":"already_used"}""")]
    [InlineData("""{"more":[[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]],"error":"already_used"}""")]
    [InlineData("""{"error":"already_used","more":""")]
    public async Task Used_before_counts_in_an_answer_that_cant_be_read_in_full(string body)
    {
        _ship.Instead = _ => Json(HttpStatusCode.BadRequest, body);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Contains("used before", attempt.Ended, StringComparison.Ordinal);
        await NothingDockedAsync(attempt);
        Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.ReusedAction);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string type = "application/json") =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) };

    [Theory]
    [InlineData(400, "text/html", "<p>A proxy's page</p>")]
    [InlineData(503, "text/html", "<p>A proxy's page</p>")]
    [InlineData(500, "text/html", "<p>A proxy's page</p>")]
    [InlineData(500, "application/json", "")]
    [InlineData(503, "application/json", """{"error":"temporarily_unavailable","error":"temporarily_unavailable"}""")]
    [InlineData(429, "application/json", """{"error":"rate_lim""")]
    [InlineData(409, "application/json", """{"error":"changed","\ud800":1}""")]
    [InlineData(200, "application/json", null)]
    [InlineData(400, "application/json", null)]
    [InlineData(503, "application/json", null)]
    public async Task Any_other_broken_answer_and_one_over_64_kib_keep_the_docking(int status, string type, string? body)
    {
        _ship.Instead = _ => Json((HttpStatusCode)status, body ?? $$"""{"error":"already_used","more":"{{new string('x', 64 * 1024)}}"}""", type);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        await RunAsync(attempt);

        Assert.Null(attempt.Ended);
        Assert.Equal((ConnectState.Problem, ConnectNext.NewAllow), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.Docking].State);
        Assert.Single(_ship.Exchanges);
        await NothingSavedAsync();
    }

    [Theory]
    [InlineData("/admin/dock/return/")]
    [InlineData("/Admin/Dock/RETURN")]
    [InlineData("/ADMIN/dock/return/")]
    public async Task The_return_belongs_to_connect_however_its_address_is_written(string path)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));

        using var response = await admin.Browser.GetAsync(new Uri(QueryHelpers.AddQueryString(path, back), UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(ShipConnect.PagePath, response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.DoesNotContain("connect_code", response.Headers.Location.OriginalString, StringComparison.Ordinal);
        await Find(admin, response)!.Work.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    [Fact]
    public async Task The_docking_page_cant_finish_what_belongs_to_connect()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await using var scope = _app.App.Services.CreateAsyncScope();

        var outcome = await DockConnect.FinishAsync(scope.ServiceProvider, admin.User, back["state"], back["result"], back["capabilities"], null, Ct);

        Assert.Equal((false, DockConnect.ConnectsElsewhere), (outcome.Succeeded, outcome.Message));
        Assert.False(await DockedAsync());
        // And Connect still can.
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, back))[ConnectPart.Docking].State);
    }

    [Theory]
    [InlineData("\"groups\"]")]
    [InlineData("\"issuer\":\"")]
    [InlineData("\"portal\":\"")]
    [InlineData("\"id\":\"")]
    [InlineData("\"secret\":\"")]
    [InlineData("\"redirectUri\":\"")]
    public async Task Half_a_character_anywhere_in_a_200_ends_it(string where)
    {
        _ship.Rewrite = json => json.Replace(where, where.EndsWith(']') ? "\"groups\",\"\\ud800\"]" : where + "\\ud800", StringComparison.Ordinal);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Contains("couldn't read all of SHIP's answer", attempt.Ended, StringComparison.Ordinal);
        await NothingDockedAsync(attempt);
    }

    /// <summary>Also not after Try again.</summary>
    private async Task NothingDockedAsync(ShipConnectAttempt attempt)
    {
        Assert.NotNull(attempt.Ended);
        await RunAsync(attempt);
        Assert.Equal((false, 0), (await DockedAsync(), await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct))));
        await NothingSavedAsync();
    }

    private async Task BreakAuditAsync(string action)
    {
        // SQLite takes no parameters in a trigger.
        var sql = "CREATE TRIGGER broken BEFORE INSERT ON AuditLog WHEN NEW.Action = '" + action + "' BEGIN SELECT RAISE(ABORT, 'broken'); END";
        await _app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(sql, Ct));
    }

    private Task<int> MendAsync() => _app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER broken", Ct));

    [Theory]
    [InlineData("mismatch")]
    [InlineData("used before")]
    [InlineData("another ship")]
    [InlineData("another issuer")]
    public async Task An_ending_holds_when_it_cant_be_written_to_the_audit_log(string what)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        switch (what)
        {
            case "mismatch": _ship.Change = answer => answer["version"] = 2; break;
            case "used before": _ship.Instead = _ => FakeShip.Error(HttpStatusCode.BadRequest, "already_used"); break;
            case "another ship": back["connect_issuer"] = "https://other.example.test"; break;
            default: _app.Idp.Others.Clear(); break;
        }

        var action = what switch { "used before" => ShipConnect.ReusedAction, "another ship" => ShipConnect.OtherShipAction, _ => ShipConnect.MismatchAction };
        await BreakAuditAsync(action);
        var before = _app.Time.GetUtcNow().UtcDateTime;
        var attempt = await FinishAsync(admin, back);
        var (after, calls) = (_app.Time.GetUtcNow().UtcDateTime, _ship.Calls);
        Assert.DoesNotContain(await AuditAsync(), a => a.Action == action);
        await MendAsync();

        Assert.DoesNotContain("went wrong in HomePort", attempt.Ended, StringComparison.Ordinal);
        await NothingDockedAsync(attempt);

        // What raises the alert comes by itself, once, with the time it happened, and nothing else is done again for it.
        await Task.WhenAll(_app.App.Services.GetRequiredService<ShipConnectAttempts>().Later.Waiting).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var entry = Assert.Single(await AuditAsync(), a => a.Action == action);
        Assert.Equal(admin.User.Id, entry.UserId);
        Assert.InRange(entry.Time, before, after);
        Assert.Equal(calls, _ship.Calls);
        await NothingDockedAsync(attempt);
    }

    [Fact]
    public async Task An_audit_entry_that_never_gets_written_is_given_up_within_the_hour()
    {
        var time = new AtOnceTime();
        var later = new AuditLater(time);
        var (tries, givenUp) = (0, 0);
        later.Add(() => ++tries < 0 ? Task.CompletedTask : throw new TimeoutException("Made up."), () => givenUp++);
        await Task.WhenAll(later.Waiting).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(1, givenUp);
        Assert.Equal(time.Waits.Count, tries);
        Assert.InRange(time.Waits.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait), TimeSpan.FromMinutes(30), ShipConnectAttempts.KeptFor);
    }

    [Fact]
    public void Only_so_many_audit_entries_wait_at_once()
    {
        var later = new AuditLater(new TimerTime());
        var givenUp = 0;
        for (var i = 0; i < AuditLater.Max + 3; i++)
        {
            later.Add(() => Task.CompletedTask, () => givenUp++);
        }

        Assert.Equal((AuditLater.Max, 3), (later.Waiting.Count, givenUp));
    }

    /// <summary>Every wait is over right away.</summary>
    private sealed class AtOnceTime : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Add(dueTime);
            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    [Theory]
    [InlineData(400, "invalid_grant")]
    [InlineData(500, "server_error")]
    public async Task A_refusal_that_keeps_the_docking_keeps_it_when_the_audit_log_fails(int status, string error)
    {
        _ship.Instead = _ => FakeShip.Error((HttpStatusCode)status, error);
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await BreakAuditAsync(ShipConnect.RefusedAction);

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((null, ConnectNext.NewAllow, ConnectNext.TryAgain, false), (attempt.Ended, attempt[ConnectPart.SignIn].Next, attempt[ConnectPart.Docking].Next, await DockedAsync()));
        Assert.DoesNotContain("went wrong in HomePort", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        await MendAsync();
        await RunAsync(attempt);
        Assert.True(await DockedAsync());
        await NothingSavedAsync();
    }

    [Theory]
    [InlineData("https://other.example.test/.well-known/openid-configuration", false)]
    [InlineData("http://ship.example.test/elsewhere/.well-known/openid-configuration", false)]
    [InlineData("https://ship.example.test:8443/.well-known/openid-configuration", false)]
    [InlineData("/elsewhere/.well-known/openid-configuration", true)]
    public async Task Sign_in_details_are_read_by_docks_rules(string to, bool followed)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        var moved = true;
        _ship.SignInDetails = path =>
        {
            if (!moved || path.Contains("elsewhere", StringComparison.Ordinal))
            {
                return null;
            }

            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new(to, UriKind.RelativeOrAbsolute);
            return response;
        };

        var attempt = await FinishAsync(admin, back);

        // Every read went through the handler that checks the address it dials, and none to another origin.
        Assert.NotEmpty(_ship.SignInReads);
        Assert.All(_ship.SignInReads, url => Assert.StartsWith(FakeShip.Origin + "/", url, StringComparison.Ordinal));
        Assert.Equal(_ship.SignInReads.Count(url => !moved || followed && url.Contains("elsewhere", StringComparison.Ordinal)), _app.Idp.DiscoveryRequests);
        Assert.Equal(followed ? (ConnectState.Done, ConnectNext.None) : (ConnectState.Problem, ConnectNext.TryAgain), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        if (followed)
        {
            return;
        }

        await NothingSavedAsync();
        moved = false;
        await RunAsync(attempt);
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
    }

    [Fact]
    public async Task Sign_in_details_at_an_address_dock_refuses_are_not_read()
    {
        // The real handler, on an address it may not dial.
        var read = ShipConnectDiscovery.ReadAsync(DockFetchSettings.Default, "https://127.0.0.1:9/.well-known/openid-configuration", Ct);

        Assert.True(HomePort.Web.Tabs.FrameCheck.IsBlockedAddress(await Assert.ThrowsAsync<HttpRequestException>(() => read)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_issuer_counts_before_an_address_that_isnt_https(bool afterwards)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        void Other()
        {
            _app.Idp.Others.Clear();
            _app.Idp.PlainHttpTokenEndpoint = true;
        }

        if (afterwards)
        {
            _ship.During = () =>
            {
                Other();
                return Task.CompletedTask;
            };
        }
        else
        {
            Other();
        }

        var attempt = await FinishAsync(admin, back);

        Assert.Equal(afterwards ? 1 : 0, _ship.Exchanges.Count);
        await EndedAsync(attempt, "discovery issuer");
    }

    /// <summary>Fails one database step after SHIP's good answer, then the next one, until none is left to fail.</summary>
    [Theory]
    [InlineData("read")]
    [InlineData("lock")]
    [InlineData("save")]
    public async Task HomePort_failing_at_any_step_after_a_good_answer_finishes_with_what_it_has(string kind)
    {
        var (unsaved, kept) = (0, 0);
        // Once sign-in is saved the steps after it are the docking's and the people's: a few of those are enough.
        for (var fail = 1; kept < 3; fail++)
        {
            Assert.True(fail < 1000);
            var admin = await SignInAsync();
            var back = _ship.Allow(await StartAsync(admin));
            var (count, failed) = (0, false);
            Task StepAsync()
            {
                if (Interlocked.Increment(ref count) == fail)
                {
                    failed = true;
                    throw new TimeoutException("Made up.");
                }

                return Task.CompletedTask;
            }

            _ship.During = () =>
            {
                _app.Reads.Before = kind == "read" ? _ => StepAsync() : null;
                _app.Writes.Before = kind == "lock" ? StepAsync : null;
                _app.Saves.Before = kind == "save" ? _ => StepAsync() : null;
                return Task.CompletedTask;
            };
            var attempt = await FinishAsync(admin, back);
            (_app.Reads.Before, _app.Writes.Before, _app.Saves.Before) = (null, null, null);

            // Sign-in and its secret are there together or not at all, and nothing ended.
            Assert.Null(attempt.Ended);
            var on = (await ConfigAsync()).GetProvider(OidcPresets.Ship).Enabled;
            Assert.Equal(on ? _ship.Secrets[^1] : string.Empty, await SecretAsync() ?? string.Empty);
            if (!on)
            {
                Assert.Equal((ConnectState.Problem, ConnectNext.TryAgain), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
                Assert.Contains("went wrong in HomePort", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
                unsaved++;
            }

            kept = !on ? 0 : failed ? kept + 1 : 3;
            var exchanges = _ship.Exchanges.Count;
            await RunAsync(attempt);
            Assert.Equal((ConnectState.Done, ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.Docking].State, attempt[ConnectPart.People].State));
            Assert.Equal((true, _ship.Secrets[^1], exchanges), (await DockedAsync(), await SecretAsync(), _ship.Exchanges.Count));

            await StartOverAsync();
            // HomePort reads more for every Admin there is, so without this the last step would never come.
            await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));
        }

        Assert.True(unsaved > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_homeport_itself_loses_counts_as_lost(bool hadSignIn)
    {
        if (hadSignIn)
        {
            await BrokenAsync();
        }

        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _ship.During = () => throw new TimeoutException("Made up.");

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((null, ConnectOutcome.Lost, ConnectNext.NewAllow), (attempt.Ended, attempt.Outcome, attempt[ConnectPart.SignIn].Next));
        Assert.Equal(hadSignIn, attempt[ConnectPart.SignIn].Message!.Contains("may have stopped working", StringComparison.Ordinal));
        Assert.True(await DockedAsync());
        Assert.Contains(await AuditAsync(), a => a.Action == ShipConnect.RefusedAction && a.Detail!.Contains("HomePort failed", StringComparison.Ordinal));
        await RunAsync(attempt);
        Assert.Single(_ship.Exchanges);
    }

    [Theory]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(204)]
    public async Task Another_good_status_keeps_the_docking_and_says_the_older_secret_may_be_gone(int status)
    {
        await BrokenAsync();
        _ship.Instead = _ => FakeShip.Error((HttpStatusCode)status, "nothing");
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        await RunAsync(attempt);

        Assert.Equal((null, ConnectNext.NewAllow, true), (attempt.Ended, attempt[ConnectPart.SignIn].Next, await DockedAsync()));
        Assert.Contains("may have stopped working", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Single(_ship.Exchanges);
    }

    /// <summary>SHIP sign-in that's on, without its secret.</summary>
    private async Task BrokenAsync(Action<OidcSettings>? global = null, Action<OidcProviderSettings>? provider = null)
    {
        await _app.ConfigureAsync(OidcPresets.Ship, global, p =>
        {
            (p.DiscoveryUrl, p.Scopes) = (FakeShip.Origin + "/.well-known/openid-configuration", ["openid", "profile", "email", "groups"]);
            provider?.Invoke(p);
        });
        await using var scope = _app.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), string.Empty, Ct);
    }

    [Theory]
    [InlineData("token_endpoint")]
    [InlineData("http")]
    public async Task Incomplete_sign_in_details_keep_the_docking_and_the_secret_and_only_they_are_read_again(string what)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _ship.During = () =>
        {
            _ship.SignInDetails = _ => Details(FakeShip.Origin, what);
            return Task.CompletedTask;
        };

        var attempt = await FinishAsync(admin, back);

        var step = attempt[ConnectPart.SignIn];
        Assert.Equal((null, ConnectState.Problem, ConnectNext.TryAgain, true), (attempt.Ended, step.State, step.Next, await DockedAsync()));
        Assert.Contains(what == "http" ? "isn't https" : "token_endpoint is missing", step.Message, StringComparison.Ordinal);
        await NothingSavedAsync();
        await RunAsync(attempt);
        Assert.Equal(ConnectNext.TryAgain, attempt[ConnectPart.SignIn].Next);

        _ship.SignInDetails = null;
        await RunAsync(attempt);

        Assert.Equal((ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.People].State));
        Assert.Equal(_ship.Secrets.Single(), await SecretAsync());
        Assert.Single(_ship.Exchanges);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://other.example.test")]
    public async Task Sign_in_details_without_the_right_issuer_end_it_also_after_incomplete_ones(string? issuer)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _ship.During = () =>
        {
            _ship.SignInDetails = _ => Details(issuer, "");
            return Task.CompletedTask;
        };
        await EndedAsync(await FinishAsync(admin, back), "discovery issuer");
    }

    private static HttpResponseMessage Details(string? issuer, string without)
    {
        var details = new Dictionary<string, string?>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = FakeShip.Origin + "/authorize",
            ["token_endpoint"] = (without == "http" ? "http://ship.example.test" : FakeShip.Origin) + "/token",
            ["jwks_uri"] = FakeShip.Origin + "/jwks",
        };
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(details.Where(d => d.Value is not null && d.Key != without).ToDictionary()), System.Text.Encoding.UTF8, "application/json"),
        };
    }

    private async Task StartOverAsync()
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(DockApps.Section, new DockApps(), Ct);
        await store.SaveAsync(OidcSettings.Section, new OidcSettings(), Ct);
        await store.SaveAsync(OidcProviderSettings.SectionFor(OidcPresets.Ship), new OidcProviderSettings(), Ct);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), string.Empty, Ct);
        await _app.WithDbAsync(db => db.Tabs.Where(t => t.Url!.StartsWith(FakeShip.Origin)).ExecuteDeleteAsync(Ct));
    }

    [Theory]
    [InlineData(400, "invalid_grant")]
    [InlineData(409, "changed")]
    [InlineData(400, "invalid_request")]
    [InlineData(400, "unsupported_version")]
    [InlineData(404, "not_found")]
    [InlineData(500, "server_error")]
    [InlineData(502, "bad_gateway")]
    [InlineData(201, "nothing")]
    public async Task Any_other_final_answer_still_saves_the_docking(int status, string error)
    {
        _ship.Instead = _ => FakeShip.Error((HttpStatusCode)status, error);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Null(attempt.Ended);
        Assert.Equal((ConnectState.Problem, ConnectNext.NewAllow, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next, attempt[ConnectPart.Docking].State));
        Assert.True(await DockedAsync());
        Assert.DoesNotContain(await AuditAsync(), a => a.Action == ShipConnect.MismatchAction);
        await NothingSavedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_discovery_document_of_another_issuer_ends_it(bool afterwards)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        if (afterwards)
        {
            _ship.During = () =>
            {
                _app.Idp.Others.Clear();
                return Task.CompletedTask;
            };
        }
        else
        {
            _app.Idp.Others.Clear();
        }

        var attempt = await FinishAsync(admin, back);

        Assert.Equal(afterwards ? 1 : 0, _ship.Exchanges.Count);
        await EndedAsync(attempt, "discovery issuer");
    }

    [Fact]
    public async Task The_docking_waits_while_the_sign_in_details_cant_be_read_and_another_issuer_ends_it()
    {
        var admin = await SignInAsync();
        var attempt = await WaitingAsync(admin);
        Assert.Equal((ConnectState.Waiting, false), (attempt[ConnectPart.Docking].State, await DockedAsync()));

        _app.Idp.Others.Clear();
        await RunAsync(attempt);

        await EndedAsync(attempt, "discovery issuer");
    }

    [Fact]
    public async Task Sign_in_details_that_cant_be_read_are_tried_again_without_ship()
    {
        var admin = await SignInAsync();
        var attempt = await WaitingAsync(admin);
        Assert.Equal(ConnectNext.TryAgain, attempt[ConnectPart.SignIn].Next);
        await NothingSavedAsync();

        _app.Idp.DiscoveryDown = false;
        _app.Time.Offset += TimeSpan.FromMinutes(5);
        Connect.Run(attempt);
        await attempt.Work;

        Assert.Equal((ConnectState.Done, ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.People].State, attempt[ConnectPart.Docking].State));
        Assert.True(await DockedAsync());
        Assert.Single(_ship.Exchanges);
        Assert.Equal(_ship.Secrets.Single(), await SecretAsync());
    }

    [Fact]
    public async Task A_second_ship_is_refused_at_the_start_and_again_right_before_the_exchange()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await _app.ConfigureAsync(OidcPresets.Ship, provider: p => p.DiscoveryUrl = "https://old.example.test/.well-known/openid-configuration");

        var attempt = await FinishAsync(admin, back);

        Assert.Contains("https://old.example.test", attempt.Ended, StringComparison.Ordinal);
        Assert.Empty(_ship.Exchanges);
        Assert.False(await DockedAsync());
        Assert.Contains("https://old.example.test", (await TryStartAsync(admin)).Error!.Message, StringComparison.Ordinal);
        Assert.Equal(FakeIdp.ClientSecret, await SecretAsync());
    }

    [Fact]
    public async Task An_admin_who_isnt_one_any_more_sends_nothing()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));

        using var response = await ReturnAsync(admin, back);
        if (Find(admin, response) is { } attempt)
        {
            await attempt.Work;
            Assert.NotNull(attempt.Ended);
        }

        Assert.Empty(_ship.Exchanges);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task A_changed_account_needs_a_new_confirmation()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "changed"), Ct));

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((ConnectState.Problem, ConnectNext.NewAllow), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Contains("SHIP wasn't asked for anything", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        // The secret that works now still does.
        Assert.Equal(0, _ship.Calls);
        await NothingSavedAsync();
    }

    /// <summary>SHIP's new secret is there, but its sign-in details can't be read yet.</summary>
    private async Task<ShipConnectAttempt> WaitingAsync(Admin admin, Dictionary<string, string?>? back = null)
    {
        back ??= _ship.Allow(await StartAsync(admin));
        _ship.During = () =>
        {
            _app.Idp.DiscoveryDown = true;
            return Task.CompletedTask;
        };
        var attempt = await FinishAsync(admin, back);
        _ship.During = null;
        Assert.NotNull(attempt.Registration);
        _app.Idp.DiscoveryDown = false;
        return attempt;
    }

    private async Task RunAsync(ShipConnectAttempt attempt)
    {
        Connect.Run(attempt);
        await attempt.Work;
    }

    /// <summary>SHIP sign-in that works, but without people, so connecting replaces its secret.</summary>
    private async Task<string> ReplacingAsync(Admin admin)
    {
        await _app.ConfigureAsync(OidcPresets.Ship, provider: p => p.DiscoveryUrl = FakeShip.Origin + "/.well-known/openid-configuration");
        _app.Ship.Instead = request => request.RequestUri!.AbsolutePath.Contains("token", StringComparison.Ordinal)
            ? FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest) : null;
        var start = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true, ReplacesSignIn: true), Confirmed.Passed, Ct);
        return start.Url!;
    }

    [Fact]
    public async Task An_account_changed_after_the_exchange_confirms_again_without_asking_ship()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await ReplacingAsync(admin));
        _ship.During = () => _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "changed"), Ct));

        var attempt = await FinishAsync(admin, back);

        Assert.Equal(ConnectNext.Confirm, attempt[ConnectPart.SignIn].Next);
        Assert.Contains("may have stopped working", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Equal(FakeIdp.ClientSecret, await SecretAsync());
        Assert.NotNull((await Connect.ConfirmAgainAsync(admin.User, attempt.Id, new Confirmation(null), Ct))?.Ask);
        Assert.NotNull(await Connect.ConfirmAgainAsync((await SignInAsync()).User, attempt.Id, Confirmed.Passed, Ct));
        Assert.Null(await Connect.ConfirmAgainAsync(admin.User, attempt.Id, Confirmed.Passed, Ct));
        await attempt.Work;
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
        Assert.Equal(_ship.Secrets.Single(), await SecretAsync());
    }

    [Theory]
    [InlineData("role")]
    [InlineData("details")]
    [InlineData("lost")]
    [InlineData("already_used")]
    public async Task Once_the_code_went_out_the_page_says_the_old_sign_in_may_have_stopped(string what)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await ReplacingAsync(admin));
        _ship.LoseAnswer = what == "lost";
        _ship.Instead = what == "already_used" ? _ => FakeShip.Error(HttpStatusCode.BadRequest, what) : null;
        _ship.During = async () =>
        {
            _app.Idp.DiscoveryDown = what == "details";
            if (what == "role")
            {
                await _app.AddUserAsync("other-admin", GroupLevels.Admin);
                await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));
            }
        };

        var attempt = await FinishAsync(admin, back);

        Assert.Contains("may have stopped working", attempt.Ended ?? attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Equal(FakeIdp.ClientSecret, await SecretAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_secret_is_never_saved_once_a_newer_code_went_out(bool lost)
    {
        var admin = await SignInAsync();
        var older = await WaitingAsync(admin);
        var unused = _ship.Allow(await StartAsync(admin));
        var back = _ship.Allow(await StartAsync(admin));
        _ship.LoseAnswer = lost;

        var newer = await FinishAsync(admin, back);
        await RunAsync(older);

        Assert.Contains("out of date", older.Ended, StringComparison.Ordinal);
        Assert.Null(older.Registration);
        Assert.Equal(lost ? ConnectState.Problem : ConnectState.Done, newer[ConnectPart.SignIn].State);
        Assert.Equal(lost ? null : _ship.Secrets[^1], await SecretAsync() is { Length: > 0 } saved ? saved : null);
        // One that was started before it can't send its own either.
        Assert.Contains("out of date", (await FinishAsync(admin, unused)).Ended, StringComparison.Ordinal);
        Assert.Equal(2, _ship.Calls);
    }

    [Fact]
    public async Task What_waits_is_dropped_after_an_hour_and_says_so()
    {
        var admin = await SignInAsync();
        var attempt = await WaitingAsync(admin);
        _app.Time.Offset += TimeSpan.FromMinutes(61);

        await RunAsync(attempt);

        Assert.Contains("more than an hour ago", attempt.Ended, StringComparison.Ordinal);
        Assert.Null(attempt.Registration);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task The_hour_ends_by_itself()
    {
        var time = new TimerTime();
        var attempts = new ShipConnectAttempts(time);
        var attempt = new ShipConnectAttempt
        {
            Id = "id", Admin = CurrentUser.Guest, Ship = FakeShip.Origin, Host = Current, State = "state", Created = time.GetUtcNow().UtcDateTime, TabName = "SHIP", AsksSignIn = true, AsksPeople = true,
            AsksFullApp = true, ProviderId = OidcPresets.Ship, RedirectUri = "", SignedOutUri = "", LogoutUri = "", Stamp = "", HadSignIn = false, Verifier = "verifier",
        };
        attempts.Add(attempt);
        Assert.Equal(ShipConnectAttempts.KeptFor, time.Due);
        Assert.True(attempt.TryBegin());

        time.Fire!();
        Assert.Null(attempt.Ended);
        attempt.Registration = new("id", "secret", [], true, true);
        attempt.Finish();
        time.Fire();

        Assert.NotNull(attempt.Ended);
        Assert.Equal((null, null), (attempt.Registration, attempt.Verifier));
        await Task.CompletedTask;
    }

    private sealed class TimerTime : TimeProvider
    {
        public TimeSpan Due { get; private set; }

        public Action? Fire { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (Due, Fire) = (dueTime, () => callback(state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_database_error_at_the_return_leaves_something_to_try_again()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await _app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER broken BEFORE INSERT ON AuditLog WHEN NEW.Action = 'oidc.connect-return' BEGIN SELECT RAISE(ABORT, 'broken'); END", Ct));

        var attempt = await FinishAsync(admin, back);

        Assert.All(Enum.GetValues<ConnectPart>(), part => Assert.Equal((ConnectState.Problem, ConnectNext.TryAgain), (attempt[part].State, attempt[part].Next)));
        Assert.Equal(0, _ship.Calls);
        await _app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER broken", Ct));
        await RunAsync(attempt);
        Assert.All(Enum.GetValues<ConnectPart>(), part => Assert.Equal(ConnectState.Done, attempt[part].State));
    }

    [Fact]
    public async Task A_save_the_database_refuses_sends_nothing()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        await _app.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER broken BEFORE INSERT ON AuditLog WHEN NEW.Action = 'oidc.connect-done' BEGIN SELECT RAISE(ABORT, 'broken'); END", Ct));

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((ConnectState.Problem, ConnectNext.TryAgain), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Equal(0, _ship.Calls);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task A_ship_thats_busy_for_too_long_isnt_called_unreachable()
    {
        _ship.Instead = _ => FakeShip.Error(HttpStatusCode.TooManyRequests, "rate_limited", retryAfter: 300);
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Contains("too busy", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Contains(await AuditAsync(), a => a.Action == ShipConnect.ExpiredAction && a.Detail!.Contains("too busy", StringComparison.Ordinal));
        // SHIP's answer about everything inside HomePort never came either.
        Assert.Null(attempt.FullApp);
    }

    [Fact]
    public async Task A_return_after_ten_minutes_is_audited_and_used_for_nothing()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _app.Time.Offset += TimeSpan.FromMinutes(11);

        var attempt = await FinishAsync(admin, back);

        Assert.Contains("10 minutes", attempt.Ended, StringComparison.Ordinal);
        var audit = await AuditAsync();
        Assert.Contains(audit, a => a.Action == ShipConnect.ReturnAction && a.Detail!.Contains("sign-in \"allowed\"", StringComparison.Ordinal));
        Assert.Contains(audit, a => a.Action == ShipConnect.ExpiredAction);
        Assert.Equal(0, _ship.Calls);
        Assert.False(await DockedAsync());
    }

    [Fact]
    public async Task A_tab_that_opens_ship_in_a_new_window_is_named_beforehand()
    {
        await _app.WithDbAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Our SHIP", Url = FakeShip.Origin + "/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User });
            return await db.SaveChangesAsync(Ct);
        });

        Assert.Equal("Our SHIP", (await Connect.LookAsync(FakeShip.Origin, Current, Ct)).OtherTab);
    }

    /// <summary>Single sign-on as an earlier SHIP left it: off, with a mapping that makes Admins.</summary>
    private Task LeftoversAsync(bool own = false, string group = "Crew") => _app.ConfigureAsync(OidcPresets.Ship, s =>
    {
        s.Enabled = false;
        s.UpdateGroupsOnLogin = true;
        s.GroupMappings = own ? [] : new() { [group] = GroupLevels.Admin, ["Family"] = GroupLevels.PowerUser };
    }, p =>
    {
        (p.Enabled, p.DiscoveryUrl, p.ClientId, p.LinkAdmins, p.TrustUsernames) = (false, string.Empty, string.Empty, true, true);
        p.GroupMappings = own ? new() { [group] = GroupLevels.Admin } : [];
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mappings_that_make_admins_wait_for_a_tick_and_an_earlier_trust_goes(bool own)
    {
        await LeftoversAsync(own);
        SaysNames();
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        var provider = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
        Assert.True(attempt[ConnectPart.SignIn].State == ConnectState.Done, attempt[ConnectPart.SignIn].Message);
        Assert.Equal((false, false), (provider.LinkAdmins, provider.TrustUsernames));
        Assert.Contains("groups", provider.Scopes);
        Assert.Equal(["Crew"], provider.HeldGroups!);

        var held = Assert.Single(await HeldMappings.ReadAsync(_app.Scopes, admin.User, OidcPresets.Ship, Ct));
        Assert.Equal((GroupLevels.Admin, "anna, ben"), (held.Level, string.Join(", ", held.People!.Values.Order(StringComparer.Ordinal))));

        // Not by anyone else, not unconfirmed, and not for people the Admin didn't see.
        Assert.Empty(await HeldMappings.ReadAsync(_app.Scopes, (await SignInAsync(GroupLevels.CoAdmin)).User, OidcPresets.Ship, Ct));
        Assert.NotNull((await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, new Confirmation(null), Ct))?.Ask);
        var fewer = held with { People = held.People!.Take(1).ToDictionary() };
        Assert.Equal(HeldMappings.Changed, (await HeldMappings.AllowAsync(_app.Scopes, admin.User, fewer, Confirmed.Passed, Ct))?.Message);
        Assert.Equal(["Crew"], (await ConfigAsync()).GetProvider(OidcPresets.Ship).HeldGroups!);

        Assert.Null(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));
        Assert.Empty((await ConfigAsync()).GetProvider(OidcPresets.Ship).HeldGroups!);
        Assert.True(await _app.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == OidcAdminActions.AdminGroupsAction && a.Detail!.Contains("Crew"), Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_in_after_connect_gets_no_level_from_a_held_mapping_whatever_ship_sends(bool asksForGroups)
    {
        await LeftoversAsync();
        SaysNames();
        _ship.Change = answer =>
        {
            var client = (Dictionary<string, object?>)answer["client"]!;
            (client["id"], client["secret"]) = (FakeIdp.ClientId, FakeIdp.ClientSecret);
            answer["scopes"] = asksForGroups ? ["openid", "profile", "groups"] : new[] { "openid", "profile" };
        };
        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        _app.Idp.TokenIssuer = FakeShip.Origin;
        _app.Idp.Claims["groups"] = new[] { "Crew", "Family" };
        using var browser = await BrowserAsync(null);
        async Task<int> LevelAsync()
        {
            using var response = await _app.SignInAsync(browser, OidcPresets.Ship);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return (await _app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "alice", Ct))).GroupId;
        }

        Assert.Equal(GroupLevels.PowerUser, await LevelAsync());
        // And again, when the account is there already.
        Assert.Equal(GroupLevels.PowerUser, await LevelAsync());

        // The mapping taken away and added again is still held, whoever saves it.
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var global = (await ConfigAsync()).Global;
        var without = HomePort.Web.Components.Admin.FormSnapshot.Copy(global);
        without.GroupMappings!.Remove("Crew");
        await store.SaveAsync(OidcSettings.Section, without, Ct);
        var form = HomePort.Web.Components.Admin.FormSnapshot.Copy((await ConfigAsync()).GetProvider(OidcPresets.Ship));
        form.Name = "Our SHIP";
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, SecretStore.Masked, Confirmed.Passed, Ct));
        await store.SaveAsync(OidcSettings.Section, global, Ct);
        Assert.Equal(GroupLevels.PowerUser, await LevelAsync());

        var held = Assert.Single(await HeldMappings.ReadAsync(_app.Scopes, admin.User, null, Ct));
        Assert.Null(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));
        _app.Idp.Claims["amr"] = new[] { "mfa" };
        Assert.Equal(GroupLevels.Admin, await LevelAsync());
    }

    [Fact]
    public async Task A_working_sign_in_under_another_providers_name_isnt_replaced()
    {
        await _app.ConfigureAsync("generic", provider: p => (p.Name, p.DiscoveryUrl) = ("Our login", FakeShip.Origin + "/.well-known/openid-configuration"));
        var admin = await SignInAsync();

        var start = await TryStartAsync(admin);

        Assert.True(start.Url is not null, start.Error?.Message);
        Assert.DoesNotContain("connect_", start.Url, StringComparison.Ordinal);
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, _ship.Allow(start.Url!)))[ConnectPart.Docking].State);
        Assert.Equal(0, _ship.Calls);
    }

    /// <summary>The page with SHIP's people finds SHIP by what was saved for signing in, so it needs no tab and no name that says SHIP.</summary>
    [Fact]
    public async Task Ship_under_another_providers_name_is_known_without_its_tab()
    {
        await _app.ConfigureAsync("generic", provider: p => (p.Name, p.DiscoveryUrl) = ("Our login", FakeShip.Origin + "/.well-known/openid-configuration"));
        await using var scope = _app.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName("generic"), string.Empty, Ct);
        var admin = await SignInAsync();
        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        Assert.Equal(("generic", ConnectState.Done, ConnectState.Done), (attempt.ProviderId, attempt[ConnectPart.SignIn].State, attempt[ConnectPart.People].State));
        // As when the docking didn't work out.
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(DockApps.Section, new DockApps(), Ct);
        await _app.WithDbAsync(db => db.Tabs.Where(t => t.Url!.StartsWith(FakeShip.Origin)).ExecuteDeleteAsync(Ct));
        var read = await ShipDirectoryAdmin.ReadShipAsync(_app.Scopes, admin.User, Ct);
        Assert.True(read.Snapshot is { People.Count: > 0 }, read.Problem);

        // A save of the page keeps it; another address is somebody else until Connect says so.
        var form = (await ConfigAsync()).GetProvider("generic");
        form.Name = "Our other login";
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, "generic", form, SecretStore.Masked, Confirmed.Passed, Ct));
        Assert.NotNull((await ShipDirectoryAdmin.ReadShipAsync(_app.Scopes, admin.User, Ct)).Snapshot);
        form = (await ConfigAsync()).GetProvider("generic");
        form.DiscoveryUrl = "https://id.example.test/.well-known/openid-configuration";
        await store.SaveAsync(OidcProviderSettings.SectionFor("generic"), form, Ct);
        Assert.Contains("Set up SHIP sign-in first", (await ShipDirectoryAdmin.ReadShipAsync(_app.Scopes, admin.User, Ct)).Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OidcProviderSettings.AuthSecret)]
    [InlineData(OidcProviderSettings.AuthNone)]
    public async Task A_working_sign_in_gets_a_new_secret_only_when_the_admin_says_so(string auth)
    {
        await _app.ConfigureAsync(OidcPresets.Ship, provider: p => (p.DiscoveryUrl, p.ClientAuth) = (FakeShip.Origin + "/.well-known/openid-configuration", auth));
        _app.Ship.Instead = request => request.RequestUri!.AbsolutePath.Contains("token", StringComparison.Ordinal)
            ? FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest) : null;
        var admin = await SignInAsync();

        var start = await TryStartAsync(admin);

        Assert.Equal((true, null), (start.Replaces, start.Url));
        Assert.Empty(await AuditAsync());
        Assert.DoesNotContain("connect_", (await TryStartAsync(admin, people: false)).Url!, StringComparison.Ordinal);
        var agreed = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true, ReplacesSignIn: true), Confirmed.Passed, Ct);
        Assert.Contains("connect_want=sign-in%20people", agreed.Url!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("unreadable")]
    [InlineData("missing file")]
    [InlineData("empty file")]
    public async Task A_sign_in_without_the_secret_it_needs_is_set_up_again(string what)
    {
        var file = Path.Combine(_app.SecretFilesPath, "ship-" + Guid.NewGuid().ToString("N"));
        if (what == "empty file")
        {
            await File.WriteAllTextAsync(file, string.Empty, Ct);
        }

        await _app.ConfigureAsync(OidcPresets.Ship, provider: p =>
        {
            p.DiscoveryUrl = FakeShip.Origin + "/.well-known/openid-configuration";
            p.ClientSecretFile = what.EndsWith("file", StringComparison.Ordinal) ? SecretStore.FileReferencePrefix + file : string.Empty;
        });
        await _app.WithDbAsync(db =>
        {
            var stored = db.Secrets.Where(s => s.Name == OidcProviderSettings.SecretName(OidcPresets.Ship));
            return what == "unreadable" ? stored.ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedValue, "not-readable"), Ct) : stored.ExecuteDeleteAsync(Ct);
        });
        var admin = await SignInAsync();

        // Also when people aren't asked for: signing in is what's broken.
        var start = await TryStartAsync(admin, people: false);

        Assert.False(start.Replaces);
        Assert.Contains("connect_want=sign-in", start.Url!, StringComparison.Ordinal);
        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, _ship.Allow(start.Url!)))[ConnectPart.SignIn].State);
        Assert.Equal(string.Empty, (await ProviderAsync()).ClientSecretFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_changed_public_address_needs_a_new_allow(bool afterExchange)
    {
        var options = _app.App.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>();
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        ShipConnectAttempt attempt;
        if (afterExchange)
        {
            attempt = await WaitingAsync(admin, back);
            Assert.Equal(ConnectNext.TryAgain, attempt[ConnectPart.SignIn].Next);
            _app.Idp.DiscoveryDown = false;
            options.PublicUrl = "https://new.example.test";
            Connect.Run(attempt);
            await attempt.Work;
        }
        else
        {
            // The old address isn't served any more, so straight to what the return does.
            options.PublicUrl = "https://new.example.test";
            attempt = Connect.Accept(back["state"], admin.User, new("allowed", back["capabilities"], null, null, ["allowed"], [back["connect_code"]!], [FakeShip.Origin]))!;
            await attempt.Work;
        }

        Assert.Contains("address changed", attempt.Ended, StringComparison.Ordinal);
        Assert.Null(attempt.Registration);
        Assert.Equal(afterExchange ? 1 : 0, _ship.Calls);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task A_group_ship_doesnt_show_cant_be_allowed()
    {
        await LeftoversAsync(group: "Secret admins");
        SaysNames();
        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        var held = Assert.Single(await HeldMappings.ReadAsync(_app.Scopes, admin.User, OidcPresets.Ship, Ct));

        Assert.Null(held.People);
        Assert.NotNull(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));
        Assert.Equal(["Secret admins"], (await ConfigAsync()).GetProvider(OidcPresets.Ship).HeldGroups!);
    }

    [Fact]
    public async Task A_form_from_before_the_connect_doesnt_let_a_held_mapping_go()
    {
        await LeftoversAsync();
        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        var form = HomePort.Web.Components.Admin.FormSnapshot.Copy((await ConfigAsync()).GetProvider(OidcPresets.Ship));
        (form.HeldGroups, form.Name) = ([], "Our SHIP");

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, SecretStore.Masked, Confirmed.Passed, Ct));

        var saved = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
        Assert.Equal(("Our SHIP", "Crew"), (saved.Name, Assert.Single(saved.HeldGroups!)));
    }

    [Fact]
    public async Task Connecting_again_keeps_the_settings_and_replaces_the_secret()
    {
        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin, people: false)));
        _app.Ship.Instead = _ => FakeShipFeed.Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);

        var asked = await StartAsync(admin);
        Assert.False(Query(asked).ContainsKey("fullApp"));
        _app.Ship.Instead = null;
        var attempt = await FinishAsync(admin, _ship.Allow(asked));

        Assert.Equal(ConnectState.Done, attempt[ConnectPart.People].State);
        Assert.Equal(2, _ship.Secrets.Count);
        Assert.Equal(_ship.Secrets[1], await SecretAsync());
        await using var scope = _app.App.Services.CreateAsyncScope();
        Assert.Single((await DockApps.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).Apps);
    }

    [Fact]
    public async Task A_late_return_changes_nothing()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _app.Time.Offset += TimeSpan.FromMinutes(11);

        Assert.Contains("expired", (await FinishAsync(admin, back)).Ended, StringComparison.Ordinal);
        Assert.Empty(_ship.Exchanges);
        Assert.False(await DockedAsync());
    }

    [Theory]
    [InlineData("https://ship.example.test", "https://ship.example.test")]
    [InlineData("https://ship.example.test:8443/", "https://ship.example.test:8443")]
    [InlineData("http://ship.example.test", null)]
    [InlineData("ship.example.test", null)]
    [InlineData("https://ship.example.test/x", null)]
    [InlineData("https://ship.example.test/?a=b", null)]
    [InlineData("https://u:p@ship.example.test", null)]
    [InlineData("javascript:alert(1)", null)]
    public async Task Ships_own_link_only_fills_in_an_address(string given, string? filled)
    {
        var admin = await SignInAsync();

        using var response = await admin.Browser.GetAsync(new Uri("/connect/ship?address=" + Uri.EscapeDataString(given), UriKind.Relative), Ct);

        Assert.Equal(filled is null ? "/admin/connect/ship" : QueryHelpers.AddQueryString("/admin/connect/ship", "address", filled), response.Headers.Location!.OriginalString);
        using var page = await admin.Browser.GetAsync(response.Headers.Location, Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Equal(filled is not null, Shown().IsMatch(html));
        Assert.Empty(_ship.App.Requests);
        Assert.Empty(_ship.Exchanges);
    }

    [Fact]
    public async Task The_page_and_ships_link_are_for_admins()
    {
        var coAdmin = await SignInAsync(GroupLevels.CoAdmin);
        foreach (var path in new[] { "/connect/ship?address=https://ship.example.test", "/admin/connect/ship" })
        {
            using var response = await coAdmin.Browser.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("/admin/connect/ship", response.Headers.Location?.OriginalString.Split('?')[0] ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("SHIP", "/tab/SHIP")]
    [InlineData("A/B", "/tab/A%2FB")]
    [InlineData("A\\B", null)]
    public void A_tabs_own_path_is_only_sent_when_it_fits(string name, string? path) => Assert.Equal(path, ShipConnect.TabReference(name));

    [GeneratedRegex("data-hp-connect-ship[^>]*>https://ship\\.example\\.test")]
    private static partial Regex Shown();
}
