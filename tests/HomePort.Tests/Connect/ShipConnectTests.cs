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
        Assert.True((await TryStartAsync(admin)).Nothing);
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

    [Fact]
    public async Task A_ship_without_the_exchange_is_refused_and_nothing_starts()
    {
        _ship.Supported = false;
        var admin = await SignInAsync();

        Assert.Equal(ShipConnect.NotSupported, (await TryStartAsync(admin)).Error?.Message);
        Assert.Empty(await AuditAsync());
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

    public static TheoryData<int, string?> Spent => new()
    {
        { 400, "invalid_grant" }, { 400, "already_used" }, { 409, "changed" }, { 400, "invalid_request" }, { 400, "unsupported_version" },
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
        Assert.Equal(error == "already_used", (await AuditAsync()).Any(a => a.Action == ShipConnect.ReusedAction));
    }

    [Fact]
    public async Task A_lost_answer_isnt_asked_for_again()
    {
        _ship.LoseAnswer = true;
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal(ConnectNext.NewAllow, attempt[ConnectPart.SignIn].Next);
        Assert.Single(_ship.Exchanges);
        await NothingSavedAsync();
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

        Assert.Equal(ConnectNext.NewAllow, attempt[ConnectPart.SignIn].Next);
        await NothingSavedAsync();
        var audit = Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.MismatchAction);
        Assert.Equal($"{FakeShip.Origin}: {part}", audit.Detail);
    }

    [Fact]
    public async Task Sign_in_details_that_cant_be_read_are_tried_again_without_ship()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _app.Idp.DiscoveryDown = true;

        var attempt = await FinishAsync(admin, back);
        Assert.Equal(ConnectNext.TryAgain, attempt[ConnectPart.SignIn].Next);
        await NothingSavedAsync();

        _app.Idp.DiscoveryDown = false;
        _app.Time.Offset += TimeSpan.FromMinutes(5);
        Connect.Run(attempt);
        await attempt.Work;

        Assert.Equal((ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.People].State));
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

        Assert.NotEqual(ConnectState.Done, attempt[ConnectPart.SignIn].State);
        Assert.Null(attempt.Registration);
        await NothingSavedAsync();
    }

    [Fact]
    public async Task Connecting_makes_nobody_an_admin_and_drops_an_earlier_trust()
    {
        await _app.ConfigureAsync(OidcPresets.Ship, s => { s.Enabled = false; s.GroupMappings = new() { ["Crew"] = GroupLevels.Admin }; }, p =>
        {
            p.Enabled = false;
            p.DiscoveryUrl = string.Empty;
            p.ClientId = string.Empty;
            p.LinkAdmins = true;
            p.TrustUsernames = true;
        });
        var admin = await SignInAsync();

        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        var provider = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
        Assert.True(attempt[ConnectPart.SignIn].State == ConnectState.Done, attempt[ConnectPart.SignIn].Message);
        Assert.Equal((false, false), (provider.LinkAdmins, provider.TrustUsernames));
        Assert.DoesNotContain("groups", provider.Scopes);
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
