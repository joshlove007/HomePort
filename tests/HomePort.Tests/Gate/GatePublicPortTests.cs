using System.Net;
using HomePort.Data;
using HomePort.Tests.Sso;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// HomePort's public address on another port than 443: its apps are on that port or on the standard one (Admin > Gate), and nobody
/// else's port counts.
/// </summary>
public sealed class GatePublicPortTests : IAsyncLifetime
{
    private const string App = "app.example.com";
    private const string Jellyfin = "jellyfin.example.com";
    private const string Portal = "https://portal.example.com:8443";

    private GateBackend _backend = null!;
    private HomePortFactory _factory = null!;
    private HttpClient _client = null!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static CurrentUser Admin => new(1, "admin", GroupLevels.Admin, null);

    private GateConfig Config => _factory.Services.GetRequiredService<GateConfig>();

    private HomePortOptions Options => _factory.Services.GetRequiredService<HomePortOptions>();

    public async ValueTask InitializeAsync() => _backend = await GateBackend.StartAsync();

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _backend.DisposeAsync();
    }

    [Theory]
    [InlineData(Portal, GateAppPort.HomePort, "app.example.com:8443", "portal.example.com:8443", "https://app.example.com:8443")]
    // A proxy that leaves the port out of Host, and ports a stranger made up.
    [InlineData(Portal, GateAppPort.HomePort, "app.example.com", "portal.example.com", "https://app.example.com:8443")]
    [InlineData(Portal, GateAppPort.HomePort, "app.example.com:9999", "portal.example.com:9999", "https://app.example.com:8443")]
    // Another proxy has the apps on 443, chosen or from before there was a choice.
    [InlineData(Portal, GateAppPort.Standard, "app.example.com", "portal.example.com:8443", "https://app.example.com")]
    [InlineData(Portal, null, "app.example.com", "portal.example.com:8443", "https://app.example.com")]
    [InlineData(Portal, null, "app.example.com:9999", "portal.example.com:9999", "https://app.example.com")]
    // On the standard port the choice means nothing.
    [InlineData("https://portal.example.com", GateAppPort.Standard, "app.example.com", "portal.example.com", "https://app.example.com")]
    [InlineData("https://portal.example.com", null, "app.example.com:8443", "portal.example.com", "https://app.example.com")]
    // HomePort on an IPv6 address.
    [InlineData("https://[2001:db8::1]:8443", GateAppPort.HomePort, "app.example.com:8443", "[2001:db8::1]:8443", "https://app.example.com:8443")]
    [InlineData("https://[2001:db8::1]:8443", GateAppPort.Standard, "app.example.com", "[2001:db8::1]", "https://app.example.com")]
    public async Task The_sign_in_goes_there_and_back(string portal, GateAppPort? port, string appHost, string portalHost, string origin)
    {
        await StartAsync(portal, port);
        var (session, _) = await SessionAsync();

        using var start = await SendAsync(appHost, "/calendar?week=2");
        Assert.Equal($"{portal}{GateHandshake.PortalPath}", start.Headers.Location!.GetLeftPart(UriPartial.Path));
        var state = Cookie(start, GateHandshake.StateCookie);
        var query = QueryHelpers.ParseQuery(start.Headers.Location.Query).ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        query["rd"] = "https://app.example.com:9999/calendar?week=2";
        using var issued = await SendAsync(portalHost, QueryHelpers.AddQueryString(GateHandshake.PortalPath, query), session, ("X-Forwarded-Host", "app.example.com:9999"), ("X-Forwarded-Port", "9999"));
        Assert.Equal($"{origin}{GateMiddleware.HandshakePath}", issued.Headers.Location!.GetLeftPart(UriPartial.Path));

        using var redeemed = await SendAsync(appHost, issued.Headers.Location.PathAndQuery, state);
        Assert.Equal("/calendar?week=2", redeemed.Headers.Location?.OriginalString);
        using var inside = await SendAsync(appHost, "/calendar?week=2", Cookie(redeemed, GateHandshake.HostCookie));
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
    }

    [Theory]
    [InlineData(GateAppPort.HomePort, "https://app.example.com:8443")]
    [InlineData(GateAppPort.Standard, "https://app.example.com")]
    [InlineData(null, "https://app.example.com")]
    public async Task The_loop_card_and_the_apps_own_redirects_lead_there_too(GateAppPort? port, string origin)
    {
        await StartAsync(Portal, port);
        var (session, id) = await SessionAsync();
        var app = Config.Routes.Single(route => route.Host == App).Id;
        for (var i = 0; i < 20; i++)
        {
            _factory.Services.GetRequiredService<GateSignInLoops>().Note(app, id);
        }

        using var page = await SendAsync("portal.example.com", $"/signin?{GateHandshake.LoopParameter}={app}", session);
        Assert.Contains($"href=\"{origin}/\"", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        using var redirect = await SendAsync(Jellyfin, "/open?h=Location:http://jellyfin.example.com/login");
        Assert.Equal($"{origin.Replace(App, Jellyfin, StringComparison.Ordinal)}/login", redirect.Headers.Location?.OriginalString);
    }

    /// <summary>A path app is on HomePort's own address, so the choice never moves it, also when the proxy leaves the port out.</summary>
    [Theory]
    [InlineData(Portal, GateAppPort.HomePort, "portal.example.com", "http://portal.example.com/login", "https://portal.example.com:8443/books/login")]
    [InlineData(Portal, null, "portal.example.com", "http://portal.example.com/login", "https://portal.example.com:8443/books/login")]
    [InlineData(Portal, GateAppPort.Standard, "portal.example.com", "https://portal.example.com/login", "https://portal.example.com:8443/books/login")]
    [InlineData(Portal, GateAppPort.Standard, "portal.example.com:8443", "http://portal.example.com:8443/login", "https://portal.example.com:8443/books/login")]
    [InlineData(Portal, null, "portal.example.com", "/login", "/books/login")]
    [InlineData(Portal, null, "portal.example.com", "https://other.example.com/login", "https://other.example.com/login")]
    [InlineData("https://portal.example.com", null, "portal.example.com", "http://portal.example.com/login", "https://portal.example.com/books/login")]
    [InlineData("https://[2001:db8::1]:8443", GateAppPort.HomePort, "[2001:db8::1]", "http://[2001:db8::1]/login", "https://[2001:db8::1]:8443/books/login")]
    [InlineData("https://[2001:db8::1]:8443", null, "[2001:db8::1]:8443", "https://[2001:db8::1]:8443/login", "https://[2001:db8::1]:8443/books/login")]
    public async Task A_path_app_stays_under_its_prefix(string portal, GateAppPort? port, string host, string location, string expected)
    {
        await StartAsync(portal, port);
        var (session, _) = await SessionAsync();

        using var response = await SendAsync(host, "/books/page?h=Location:" + location, session);

        Assert.Equal(expected, response.Headers.Location?.OriginalString);
    }

    /// <summary>Jellyfin's whole round trip, from a real sign-in to the page that loads with its credentials.</summary>
    [Theory]
    [InlineData(GateAppPort.HomePort, "https://jellyfin.example.com:8443")]
    [InlineData(GateAppPort.Standard, "https://jellyfin.example.com")]
    [InlineData(null, "https://jellyfin.example.com")]
    public async Task Jellyfins_round_trip_comes_back_there(GateAppPort? port, string origin)
    {
        await StartAsync(Portal, port, origin);
        var user = new User { Username = "alice-port", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
        user.PasswordHash = LocalPasswords.Hash(user, "alice-password");
        await _factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        using var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri(Portal) });
        using var signIn = await SigninFixture.CompatLoginAsync(browser, SigninFixture.NewIp(), ("username", user.Username), ("password", "alice-password"));
        signIn.EnsureSuccessStatusCode();
        var cookies = string.Join("; ", SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0])
            .Where(c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal) || c.StartsWith("__Host-" + JellyfinHandoff.HandoffCookie + "=", StringComparison.Ordinal)));
        (string, string)[] navigation = [("Sec-Fetch-Mode", "navigate"), ("Sec-Fetch-Dest", "document")];

        using var start = await SendAsync(Jellyfin, "/web/", null, navigation);
        Assert.Equal($"{Portal}{JellyfinHandshake.PortalPath}", start.Headers.Location!.GetLeftPart(UriPartial.Path));
        using var issued = await SendAsync("portal.example.com", start.Headers.Location.PathAndQuery, cookies);
        Assert.Equal($"{origin}{JellyfinHandshake.CallbackPath}", issued.Headers.Location!.GetLeftPart(UriPartial.Path));
        using var redeemed = await SendAsync(Jellyfin, issued.Headers.Location.PathAndQuery, Cookie(start, JellyfinHandshake.StateCookie), navigation);

        Assert.Equal("/web/", redeemed.Headers.Location?.OriginalString);
        Assert.Contains(SigninFixture.SetCookies(redeemed), c => c.StartsWith(JellyfinSso.CredentialsCookie + "=", StringComparison.Ordinal) && !c.Contains("1970", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://jellyfin.example.com:8443/", Portal, "jellyfin.example.com")]
    [InlineData("https://jellyfin.example.com/", Portal, null)]
    [InlineData("https://jellyfin.example.com/", "https://portal.example.com", "jellyfin.example.com")]
    [InlineData("https://jellyfin.example.com:8443/", "https://portal.example.com", null)]
    [InlineData("https://jellyfin.example.com/", null, "jellyfin.example.com")]
    public void Jellyfins_hand_off_is_for_an_address_the_gate_serves(string browserUrl, string? apps, string? host) =>
        Assert.Equal(host, JellyfinHandoff.HostOf(browserUrl, apps is null ? null : new Uri(apps)));

    [Theory]
    [InlineData("https://portal.example.com:8443/home/", GateAppPort.HomePort, "https://app.example.com:8443")]
    [InlineData("https://portal.example.com:8443/home/", GateAppPort.Standard, "https://app.example.com")]
    [InlineData("http://portal.example.com:8080", null, "http://app.example.com")]
    [InlineData("https://[2001:db8::1]:8443/", GateAppPort.HomePort, "https://app.example.com:8443")]
    [InlineData("https://[2001:db8::1]:8443/", null, "https://app.example.com")]
    [InlineData("https://portal.example.com:443", null, "https://app.example.com")]
    public void An_apps_address_has_the_chosen_port_and_nothing_else_of_homeports(string portal, GateAppPort? port, string origin)
    {
        var apps = GateSettings.AppsAt(new Uri(portal), port);

        Assert.Equal(origin, BarApps.OriginFor(App, apps));
        Assert.Equal(origin + "/", AppAddresses.HostAddress(apps, App));
    }

    /// <summary>An install without apps starts on HomePort's own port and keeps that when it gets one. One with apps is never switched.</summary>
    [Fact]
    public async Task Only_an_install_without_apps_starts_on_homeports_own_port()
    {
        _factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Portal)] };
        _client = _factory.CreateClient();
        await Config.ReloadAsync(Cancel);
        Assert.Equal(GateAppPort.HomePort, await PortAsync());

        await AddAppAsync();
        await Config.ReloadAsync(Cancel);
        Assert.Equal(8443, Config.AppsAt(new Uri(Portal)).Port);

        // As from before the setting.
        await SetPortAsync(null);
        await Config.ReloadAsync(Cancel);
        Assert.Null(await PortAsync());
        Assert.Equal(443, Config.AppsAt(new Uri(Portal)).Port);
    }

    [Fact]
    public async Task Settings_that_cant_be_read_are_left_as_they_are()
    {
        _factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Portal)] };
        _client = _factory.CreateClient();
        const string Damaged = """{"ProxyEnabled":"yes?","LanNetworks":5}""";
        await _factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == GateSettings.Section).ExecuteDeleteAsync(Cancel);
            db.Settings.Add(new SettingsSection { Name = GateSettings.Section, Json = Damaged });
            await db.SaveChangesAsync(Cancel);
        });

        await Config.ReloadAsync(Cancel);

        Assert.Equal(Damaged, await _factory.QueryAsync(db => db.Settings.Where(s => s.Name == GateSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task Choosing_a_port_asks_first_is_in_the_audit_log_and_moves_the_tabs_of_the_apps()
    {
        await StartAsync(Portal, null);
        await _factory.UpdateAsync(async db =>
        {
            var made = new Tab { Name = "Made", Url = "https://app.example.com/start?x=1", Type = TabType.NewWindow };
            var own = new Tab { Name = "Own", Url = "https://app.example.com/", Type = TabType.NewWindow };
            db.Tabs.AddRange(made, own);
            await db.SaveChangesAsync(Cancel);
            (await db.GatedApps.SingleAsync(a => a.Host == App, Cancel)).TabId = made.Id;
            await db.SaveChangesAsync(Cancel);
        });
        var refusal = new AdminError(403, "Confirm it's you first.");
        var asked = 0;
        Task<AdminError?> SaveAsync(GateAppPort port, CurrentUser caller, AdminError? answer = null) => _factory.QueryAsync(db =>
            GateAdmin.SaveAppPortAsync(db, caller, TimeProvider.System, Options, port, _ =>
            {
                asked++;
                return Task.FromResult(answer);
            }));

        Assert.Equal(AdminError.NotAuthorized, await SaveAsync(GateAppPort.HomePort, Admin with { GroupId = GroupLevels.CoAdmin }));
        Assert.Equal(refusal, await SaveAsync(GateAppPort.HomePort, Admin, refusal));
        Assert.Null(await PortAsync());
        Assert.Equal(1, asked);

        // Keeping what there is changes nothing for anybody, so it doesn't ask.
        Assert.Null(await SaveAsync(GateAppPort.Standard, Admin));
        Assert.Equal((1, (GateAppPort?)GateAppPort.Standard), (asked, await PortAsync()));

        Assert.Null(await SaveAsync(GateAppPort.HomePort, Admin));
        Assert.Equal((2, (GateAppPort?)GateAppPort.HomePort), (asked, await PortAsync()));
        Assert.Equal(["https://app.example.com:8443/start?x=1", "https://app.example.com/"],
            await _factory.QueryAsync(db => db.Tabs.Where(t => t.Name == "Made" || t.Name == "Own").OrderBy(t => t.Name).Select(t => t.Url!).ToListAsync(Cancel)));
        Assert.Equal(["Apps are reached on the standard port", "Apps are reached on HomePort's own port, 1 tab address(es) changed"],
            await _factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == "gate.addresses").OrderBy(a => a.Id).Select(a => a.Detail!).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task An_import_can_choose_the_port()
    {
        await StartAsync(Portal, null);
        var asks = new List<ConfirmGroup>();
        Task<GateImportPlan> ImportAsync(string file) => _factory.QueryAsync(async db =>
            (await GateImport.ImportAsync(db, Admin, TimeProvider.System, Options, file, (group, _) =>
            {
                asks.Add(group);
                return Task.FromResult<AdminError?>(null);
            })).Plan);

        Assert.Contains("appPort", Assert.Single((await ImportAsync("""{ "format": "homeport-gate/1.1", "appPort": "8443" }""")).Errors), StringComparison.Ordinal);
        Assert.Contains("homeport-gate/1.1", Assert.Single((await ImportAsync("""{ "format": "homeport-gate/1", "appPort": "homeport" }""")).Errors), StringComparison.Ordinal);
        Assert.Null(await PortAsync());

        var plan = await ImportAsync("""{ "format": "homeport-gate/1.1", "appPort": "homeport" }""");

        Assert.Empty(plan.Errors);
        Assert.Equal("Apps are reached on HomePort's own port.", plan.LanChange);
        Assert.Equal([ConfirmGroup.Addresses], asks);
        Assert.Equal(GateAppPort.HomePort, await PortAsync());
        Assert.Null((await ImportAsync("""{ "format": "homeport-gate/1.1", "appPort": "homeport" }""")).LanChange);
    }

    [Fact]
    public async Task The_admin_api_shows_and_sets_it_as_high_risk()
    {
        await StartAsync(Portal, null);
        var owner = await _factory.AddUserAsync("port-owner", GroupLevels.Admin);
        async Task<string> TokenAsync(params string[] scopes)
        {
            var token = ApiTokenRules.Generate();
            await _factory.UpdateAsync(async db =>
            {
                db.ApiTokens.Add(new ApiToken
                {
                    Name = "port", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
                    Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
                });
                await db.SaveChangesAsync(Cancel);
            });
            return token;
        }

        async Task<(HttpStatusCode Status, string Body)> SettingsAsync(string token, string? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Put, new Uri("https://portal.example.com/api/admin/v1/gate/settings"));
            request.Headers.Authorization = new("Bearer", token);
            request.Content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(request, Cancel);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
        }

        var write = await TokenAsync(AgentScopes.GateRead, AgentScopes.GateWrite);
        var high = await TokenAsync(AgentScopes.GateRead, AgentScopes.GateWrite, AgentScopes.AdminHigh);

        Assert.Contains("\"appPort\":null", (await SettingsAsync(write)).Body, StringComparison.Ordinal);
        var refused = await SettingsAsync(write, """{ "appPort": "homeport" }""");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("auth.high-risk", refused.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SettingsAsync(high, """{ "appPort": "8443" }""")).Status);
        Assert.Null(await PortAsync());

        Assert.Equal(HttpStatusCode.OK, (await SettingsAsync(high, """{ "appPort": "homeport" }""")).Status);
        Assert.Contains("\"appPort\":\"homeport\"", (await SettingsAsync(write)).Body, StringComparison.Ordinal);
        Assert.Equal(8443, Config.AppsAt(new Uri(Portal)).Port);
    }

    /// <summary>The wildcard has to work on the port the apps are on.</summary>
    [Theory]
    [InlineData(null, GateAppPort.HomePort, true)]
    [InlineData(null, GateAppPort.Standard, false)]
    [InlineData(443, GateAppPort.Standard, true)]
    [InlineData(443, GateAppPort.HomePort, false)]
    [InlineData(8443, GateAppPort.HomePort, true)]
    public void A_wildcard_test_counts_for_the_port_it_was_done_on(int? tested, GateAppPort port, bool counts)
    {
        var portal = new Uri(Portal);

        Assert.Equal(counts, new WildcardCheck("example.com", true, DateTime.UtcNow, "test", tested).IsFor("example.com", GateSettings.AppsAt(portal, port), portal));
    }

    [Theory]
    [InlineData(Portal, null, true, true)]
    [InlineData(Portal, GateAppPort.Standard, false, true)]
    [InlineData(Portal, GateAppPort.HomePort, false, true)]
    [InlineData("https://portal.example.com", null, false, false)]
    public async Task The_gate_page_offers_the_choice_only_on_another_port(string portal, GateAppPort? port, bool note, bool choice)
    {
        await StartAsync(portal, port);
        var (session, _) = await SessionAsync(GroupLevels.Admin);

        using var page = await SendAsync("portal.example.com", "/admin/gate", session);
        var html = await page.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(note, html.Contains("hp-app-port", StringComparison.Ordinal));
        Assert.Equal(note, html.Contains("Use port 8443", StringComparison.Ordinal));
        Assert.Equal(choice, html.Contains("Where your apps are reached", StringComparison.Ordinal));
    }

    private async Task StartAsync(string portal, GateAppPort? port, string jellyfin = "https://elsewhere.example.com")
    {
        var fake = new FakeApp();
        fake.On("POST /Users/AuthenticateByName", _ => FakeApp.Json("""{"User":{"Id":"u-alice","Name":"alice"},"AccessToken":"token-1","ServerId":"server-1"}"""));
        _factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", portal), ("HomePort:CookieDomain", portal.Contains('[', StringComparison.Ordinal) ? "" : ".example.com")],
            ConfigureServices = services => SsoFixture.Route(services, SsoHttp.Jellyfin, fake),
        };
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        await AddAppAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(JellyfinSsoSettings.Section,
                new JellyfinSsoSettings { Enabled = true, Url = "http://jellyfin.test:8096", PublicUrl = jellyfin }, Cancel);
            db.GatedApps.AddRange(
                new GatedApp { Host = Jellyfin, BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, FixHttpRedirects = true },
                new GatedApp
                {
                    Host = new Uri(portal).Host, PathPrefix = "/books", BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = GateMode.Gate, MinGroupId = GroupLevels.User,
                    SameOriginConfirmed = true, StripPathPrefix = true, FixHttpRedirects = true,
                });
            await db.SaveChangesAsync(Cancel);
        });
        await SetPortAsync(port);
        await Config.ReloadAsync(Cancel);
    }

    private Task AddAppAsync() => _factory.UpdateAsync(async db =>
    {
        db.GatedApps.Add(new GatedApp
        {
            Host = App, BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = GateMode.Gate, MinGroupId = GroupLevels.User, HostOnlyCookie = true, FixHttpRedirects = true,
        });
        await db.SaveChangesAsync(Cancel);
    });

    private Task SetPortAsync(GateAppPort? port) => _factory.UpdateAsync(async db =>
    {
        var settings = new SettingsStore(db, TimeProvider.System);
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel);
        (gate.ProxyEnabled, gate.AppPort) = (true, port);
        await settings.SaveAsync(GateSettings.Section, gate, Cancel);
    });

    private Task<GateAppPort?> PortAsync() => _factory.QueryAsync(async db =>
        (await new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section, Cancel)).AppPort);

    private async Task<(string Cookie, string Id)> SessionAsync(int group = GroupLevels.User)
    {
        var user = await _factory.AddUserAsync("port-" + Guid.NewGuid().ToString("N")[..8], group);
        using var response = await _client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var value = Assert.Single(SigninFixture.SetCookies(response), cookie => cookie.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)).Split(';')[0].Split('=', 2)[1];
        return ($"{SessionCookie.SecureName}={value}", await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Cancel)));
    }

    private static string Cookie(HttpResponseMessage response, string name) =>
        Assert.Single(SigninFixture.SetCookies(response), cookie => cookie.StartsWith($"{GateHandshake.SecurePrefix}{name}=", StringComparison.Ordinal) && !cookie.Contains("1970", StringComparison.Ordinal)).Split(';')[0];

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await _client.SendAsync(request, Cancel);
    }
}
