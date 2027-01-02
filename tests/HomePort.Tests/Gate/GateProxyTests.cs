using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Model;

namespace HomePort.Tests.Gate;

/// <summary>HomePort with the built-in gate on, a backend app on a loopback port and one gated host per scenario.</summary>
public sealed class GateFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";
    public const string Lan = "192.168.0.0/24";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    /// <summary>Sends cookies only when a test adds them.</summary>
    public HttpClient Client { get; private set; } = null!;

    internal ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>App ids by host.</summary>
    public Dictionary<string, int> Apps { get; } = [];

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)],
            ConfigureServices = services => services.AddSingleton<TimeProvider>(Clock),
        };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        GatedApp App(string host, GateMode mode = GateMode.Gate, int group = GroupLevels.User, Action<GatedApp>? configure = null)
        {
            var app = new GatedApp { Host = host, BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = mode, MinGroupId = group };
            configure?.Invoke(app);
            return app;
        }

        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, Clock);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            gate.LanNetworks = [Lan];
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.AddRange(
                App("sonarr.example.com"),
                App("admin.example.com", group: GroupLevels.Admin),
                App("vip.example.com", group: GroupLevels.Admin, configure: a => a.AllowedGroupIds = [GroupLevels.PowerUser]),
                App("lan.example.com", GateMode.Lan, GroupLevels.Admin),
                App("lanproxy.example.com", GateMode.Lan, GroupLevels.Admin, a => a.LanCidrs = ["127.0.0.0/8", "192.168.0.0/24"]),
                App("paths.example.com", GateMode.Paths, configure: a => a.PathPrefixes = ["/admin"]),
                App("maint.example.com", configure: a => (a.Maintenance, a.MaintenanceMessage) = (true, "Back at <noon>")),
                App("down.example.com", configure: a => a.BackendUrl = "http://127.0.0.1:9/"),
                App("iso.example.com", configure: a => a.HostOnlyCookie = true),
                App("iso2.example.com", configure: a => a.HostOnlyCookie = true),
                App("sso.example.com", configure: a => a.PassPortalCookies = true),
                App("rewrite.example.com", configure: a => a.PreserveHost = false),
                App("named.example.com", configure: a => (a.ForwardCookies, a.CookieAllowList) = (GateCookieForwarding.OnlyNamed, ["SonarrAuth", "app_*"])),
                App("off.example.com", configure: a => a.Enabled = false));
            await db.SaveChangesAsync();
            foreach (var app in await db.GatedApps.ToListAsync())
            {
                Apps[app.Host] = app.Id;
            }
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class GateProxyTests(GateFixture fixture) : IClassFixture<GateFixture>
{
    private const string Proxy = "127.0.0.1";
    private const string ClientIp = "10.20.30.40";

    // HomePort's public URL is https here, so the gate's cookies carry the __Host- prefix.
    private const string HostCookie = GateHandshake.SecurePrefix + GateHandshake.HostCookie;
    private const string StateCookie = GateHandshake.SecurePrefix + GateHandshake.StateCookie;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task An_allowed_user_reaches_the_app_named_in_remote_headers_without_homeport_credentials_or_spoofed_headers()
    {
        var user = await AddUserAsync("allowed", GroupLevels.User, "allowed@example.test");
        var session = await SessionCookieAsync(user);
        var compatName = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var antiforgery = Factory.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name;

        using var response = await SendAsync("sonarr.example.com", "/calendar?week=2",
            $"{session}; app_session=keep-me; {compatName}=x; jellyfin_credentials=y; {antiforgery}=a; connect.sid=z; mpt=p; " +
            $"{GateHandshake.HostCookie}=h; {GateHandshake.StateCookie}=s; {HostCookie}=h; {StateCookie}=s; homeport_theme=dark",
            headers: [("Remote-User", "evil"), ("Remote-Groups", "Admin"), ("X-HomePort-User", "evil"), ("X-Forwarded-User", "evil"), ("X-Real-IP", "1.2.3.4"), ("Forwarded", "for=1.2.3.4"),
                ("Remote_User", "evil"), ("X_Forwarded_User", "evil"), ("HTTP_REMOTE_USER", "evil"), ("App_Header", "x"), ("App-Header", "kept")]);
        var echo = await EchoAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/calendar", echo.GetProperty("path").GetString());
        Assert.Equal("?week=2", echo.GetProperty("query").GetString());
        // jellyfin_credentials is for Jellyfin's host only (JellyfinHandoff).
        Assert.Equal("app_session=keep-me; connect.sid=z; mpt=p; homeport_theme=dark", EchoHeader(echo, "cookie"));
        Assert.Equal(user.Username, EchoHeader(echo, "remote-user"));
        Assert.Equal("allowed@example.test", EchoHeader(echo, "remote-email"));
        Assert.Equal("User", EchoHeader(echo, "remote-groups"));
        Assert.Null(EchoHeader(echo, "x-homeport-user"));
        Assert.Null(EchoHeader(echo, "x-forwarded-user"));
        Assert.Null(EchoHeader(echo, "forwarded"));
        Assert.DoesNotContain(echo.GetProperty("headers").EnumerateObject(), header => header.Name.Contains('_', StringComparison.Ordinal));
        Assert.Equal("kept", EchoHeader(echo, "app-header"));
        Assert.Equal(ClientIp, EchoHeader(echo, "x-real-ip"));
        Assert.Equal(ClientIp, EchoHeader(echo, "x-forwarded-for"));
        Assert.Equal("https", EchoHeader(echo, "x-forwarded-proto"));
        Assert.Equal("sonarr.example.com", EchoHeader(echo, "x-forwarded-host"));
        Assert.Equal("sonarr.example.com", EchoHeader(echo, "host"));
    }

    [Fact]
    public async Task A_forwarded_host_from_a_trusted_proxy_never_picks_the_app()
    {
        var user = await AddUserAsync("xfh", GroupLevels.User);
        var session = await SessionCookieAsync(user);

        using var sonarr = await SendAsync("sonarr.example.com", "/x", session, headers: [("X-Forwarded-Host", "admin.example.com")]);
        var echo = await EchoAsync(sonarr);
        using var admin = await SendAsync("admin.example.com", "/x", session, headers: [("X-Forwarded-Host", "sonarr.example.com")]);
        using var portal = await SendAsync("portal.example.com", "/healthz", headers: [("X-Forwarded-Host", "sonarr.example.com")]);
        using var guest = await SendAsync("sonarr.example.com", "/x?y=1", html: true, headers: [("X-Forwarded-Host", "evil.example")]);

        // The Host header picks the app and its rules; the app is told its own host, not the one the client named.
        Assert.Equal(HttpStatusCode.OK, sonarr.StatusCode);
        Assert.Equal("sonarr.example.com", EchoHeader(echo, "host"));
        Assert.Equal("sonarr.example.com", EchoHeader(echo, "x-forwarded-host"));
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
        Assert.Equal("Healthy", await portal.Content.ReadAsStringAsync(Cancel));
        // The sign-in link is on PublicUrl and comes back to the host the browser used.
        Assert.Equal($"{GateFixture.PublicUrl}/signin?rd={Uri.EscapeDataString("https://sonarr.example.com/x?y=1")}", guest.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_organizr_cookie_counts_except_on_requests_another_site_made()
    {
        var user = await AddUserAsync("compat", GroupLevels.User, password: "Correct-horse-1");
        // Without cookie handling: the client's cookie jar is for localhost, and refuses the cookie of the shared domain.
        using var login = await SigninFixture.CompatLoginAsync(fixture.Client, SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");

        using var sameSite = await SendAsync("sonarr.example.com", "/", $"{name}={token}", headers: [("Sec-Fetch-Site", "same-site")]);
        using var crossSite = await SendAsync("sonarr.example.com", "/", $"{name}={token}", headers: [("Sec-Fetch-Site", "cross-site")]);

        Assert.Equal(HttpStatusCode.OK, sameSite.StatusCode);
        Assert.Equal(user.Username, EchoHeader(await EchoAsync(sameSite), "remote-user"));
        Assert.Equal(HttpStatusCode.Unauthorized, crossSite.StatusCode);
    }

    [Fact]
    public async Task A_session_cookie_in_another_case_signs_in_but_never_reaches_the_app()
    {
        var user = await AddUserAsync("case", GroupLevels.User);
        var session = await SessionCookieAsync(user);
        var value = session[(SessionCookie.SecureName.Length + 1)..];

        using var response = await SendAsync("sonarr.example.com", "/", $"__Host-HOMEPORT_SESSION={value}; App_Cookie=1; Connect.Sid=2");
        var echo = await EchoAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(user.Username, EchoHeader(echo, "remote-user"));
        Assert.Equal("App_Cookie=1; Connect.Sid=2", EchoHeader(echo, "cookie"));
    }

    [Fact]
    public async Task A_chunked_session_ticket_signs_in_but_none_of_its_chunks_reach_the_app()
    {
        var user = await AddUserAsync("chunked", GroupLevels.User);
        var value = (await SessionCookieAsync(user))[(SessionCookie.SecureName.Length + 1)..];
        var half = value.Length / 2;
        // What ASP.NET's chunking cookie manager writes for a big ticket, and reads back ignoring case.
        var chunked = $"{SessionCookie.SecureName}=chunks-2; {SessionCookie.SecureName}C1={value[..half]}; __Host-HOMEPORT_SESSIONc2={value[half..]}";

        using var response = await SendAsync("sonarr.example.com", "/", $"{chunked}; AppC1=1; app_sessionC2=2");
        var echo = await EchoAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(user.Username, EchoHeader(echo, "remote-user"));
        Assert.Equal("AppC1=1; app_sessionC2=2", EchoHeader(echo, "cookie"));
    }

    [Fact]
    public async Task Gated_responses_are_private_and_carry_the_apps_headers_not_homeports()
    {
        var user = await AddUserAsync("headers", GroupLevels.User);
        var session = await SessionCookieAsync(user);

        using var gated = await SendAsync("sonarr.example.com", "/page", session);
        using var noStore = await SendAsync("sonarr.example.com", "/no-store", session);
        using var open = await SendAsync("paths.example.com", "/public");
        using var openSignedIn = await SendAsync("paths.example.com", "/public", session);

        Assert.True(gated.Headers.CacheControl is { Private: true, NoCache: true, Public: false, MaxAge: null }, gated.Headers.CacheControl?.ToString());
        Assert.False(gated.Headers.Contains("Content-Security-Policy"));
        Assert.False(gated.Headers.Contains("X-Frame-Options"));
        Assert.False(gated.Headers.Contains("Origin-Agent-Cluster"));
        Assert.False(gated.Headers.Contains("Cross-Origin-Opener-Policy"));
        Assert.False(gated.Headers.Contains("Cross-Origin-Resource-Policy"));
        Assert.False(gated.Headers.Contains("Content-Security-Policy-Report-Only"));
        Assert.True(noStore.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.True(open.Headers.CacheControl?.Public);
        // An open path still names a signed-in caller to the app, so that answer is theirs alone.
        Assert.Equal(user.Username, EchoHeader(await EchoAsync(openSignedIn), "remote-user"));
        Assert.True(openSignedIn.Headers.CacheControl is { Private: true, Public: false, MaxAge: null }, openSignedIn.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task An_open_path_answer_to_a_rejected_organizr_cookie_is_private()
    {
        var compatName = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));

        // The cookie doesn't sign anyone in (expired, revoked, or from another address under matchUserIP), so the gate
        // answers as for a guest. The same cookie may be good from another address or later: never cache that answer.
        using var stale = await SendAsync("paths.example.com", "/public", $"{compatName}=not-a-valid-token");

        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Null(EchoHeader(await EchoAsync(stale), "remote-user"));
        Assert.True(stale.Headers.CacheControl is { Private: true, Public: false, MaxAge: null }, stale.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task A_guests_open_path_answer_varies_on_the_cookie_and_fetch_site_besides_what_the_app_varies_on()
    {
        using var open = await SendAsync("paths.example.com", "/public");
        using var alreadyCookie = await SendAsync("paths.example.com", "/public?vary=cookie");
        using var everything = await SendAsync("paths.example.com", "/public?vary=*");

        Assert.True(open.Headers.CacheControl?.Public);
        Assert.Equal(["Accept-Encoding", "Cookie", "Sec-Fetch-Site"], open.Headers.Vary);
        // The organizr cookie doesn't count cross-site, so an app that already varies on the cookie still needs the fetch site.
        Assert.Equal(["cookie", "Sec-Fetch-Site"], alreadyCookie.Headers.Vary);
        Assert.Equal(["*"], everything.Headers.Vary);
    }

    [Fact]
    public async Task An_app_set_to_named_cookies_gets_only_those_and_its_own_cookie_names_are_offered_to_the_admin()
    {
        var user = await AddUserAsync("named", GroupLevels.User);
        var session = await SessionCookieAsync(user);

        using var response = await SendAsync("named.example.com", "/?h=Set-Cookie:SonarrAuth=new;%20HttpOnly&h=Set-Cookie:other-app=x",
            $"{session}; SonarrAuth=keep; app_theme=dark; connect.sid=seerr; jellyfin_credentials=token; Other=1");
        var echo = await EchoAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(user.Username, EchoHeader(echo, "remote-user"));
        Assert.Equal("SonarrAuth=keep; app_theme=dark", EchoHeader(echo, "cookie"));
        Assert.Equal(["SonarrAuth", "other-app"], Factory.Services.GetRequiredService<GateAppCookies>().Seen(fixture.Apps["named.example.com"]));
    }

    [Fact]
    public async Task A_reload_between_the_policy_check_and_forwarding_fails_closed()
    {
        var config = Factory.Services.GetRequiredService<GateConfig>();
        var before = config.Match(new HostString("sonarr.example.com"))!;
        var staleEndpoint = config.EndpointFor(before)!;

        await config.ReloadAsync(Cancel);
        var after = config.Match(new HostString("sonarr.example.com"))!;

        Assert.NotEqual(before.RouteId, after.RouteId);
        Assert.Null(config.EndpointFor(before));
        Assert.NotNull(config.EndpointFor(after));

        // The pipeline step itself: YARP running an endpoint from one reload for the policy of another is refused.
        await using var scope = Factory.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        GateMiddleware.SetRoute(http, after);
        http.Features.Set<IReverseProxyFeature>(new ReverseProxyFeature { Route = staleEndpoint.Metadata.GetMetadata<RouteModel>()! });
        var forwarded = false;
        await GateMiddleware.DecideAsync(http, _ =>
        {
            forwarded = true;
            return Task.CompletedTask;
        });

        Assert.False(forwarded);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
        using var afterReload = await SendAsync("sonarr.example.com", "/", await SessionCookieAsync(await AddUserAsync("reload", GroupLevels.User)));
        Assert.Equal(HttpStatusCode.OK, afterReload.StatusCode);
    }

    [Fact]
    public async Task A_guest_browser_is_sent_to_sign_in_with_the_page_and_scripts_get_401()
    {
        using var browser = await SendAsync("sonarr.example.com", "/calendar?week=2&tag=a%20b", html: true);
        using var script = await SendAsync("sonarr.example.com", "/api/series");

        Assert.Equal(HttpStatusCode.Redirect, browser.StatusCode);
        Assert.Equal($"{GateFixture.PublicUrl}/signin?rd={Uri.EscapeDataString("https://sonarr.example.com/calendar?week=2&tag=a%20b")}", browser.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, script.StatusCode);
        Assert.Empty(await script.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task The_sign_in_page_returns_people_to_gated_hosts_only()
    {
        using var client = Factory.AnonymousClient();

        using var gated = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("https://sonarr.example.com/calendar"), UriKind.Relative), Cancel);
        using var disabled = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("https://off.example.com/"), UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, gated.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, disabled.StatusCode);
    }

    [Fact]
    public async Task The_landing_page_doesnt_tell_a_guest_which_host_an_app_has()
    {
        using var client = Factory.AnonymousClient();
        var hosts = await Factory.QueryAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToDictionaryAsync(db.GatedApps, a => a.Id, a => a.Host, Cancel));

        Assert.NotEmpty(hosts);
        foreach (var (id, host) in hosts)
        {
            var html = await client.GetStringAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString($"/gate/handshake?app={id}"), UriKind.Relative), Cancel);
            Assert.Contains("Continue to your app", html, StringComparison.Ordinal);
            Assert.DoesNotContain(host, html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Signed_in_people_below_the_group_get_403_unless_an_allow_list_names_them()
    {
        var user = await SessionCookieAsync(await AddUserAsync("low", GroupLevels.User));
        var power = await SessionCookieAsync(await AddUserAsync("power", GroupLevels.PowerUser));

        using var page = await SendAsync("admin.example.com", "/", user, html: true);
        using var api = await SendAsync("admin.example.com", "/api", user);
        using var notListed = await SendAsync("vip.example.com", "/", user);
        using var listed = await SendAsync("vip.example.com", "/", power);

        Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
        Assert.Contains("No access", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, api.StatusCode);
        Assert.Empty(await api.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.Forbidden, notListed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
    }

    [Fact]
    public async Task Lan_mode_lets_lan_clients_in_only_when_their_address_is_real()
    {
        var user = await SessionCookieAsync(await AddUserAsync("lan-user", GroupLevels.User));

        using var viaProxy = await SendAsync("lan.example.com", "/", from: Proxy, clientIp: "192.168.0.10");
        using var direct = await SendAsync("lan.example.com", "/", from: "192.168.0.11", clientIp: null);
        using var spoofed = await SendAsync("lan.example.com", "/", from: "203.0.113.5", clientIp: "192.168.0.10");
        using var outside = await SendAsync("lan.example.com", "/", from: Proxy, clientIp: "203.0.113.6");
        using var outsideLowGroup = await SendAsync("lan.example.com", "/", user, from: Proxy, clientIp: "203.0.113.6");

        Assert.Equal(HttpStatusCode.OK, viaProxy.StatusCode);
        Assert.Null(EchoHeader(await EchoAsync(viaProxy), "remote-user"));
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, spoofed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, outside.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, outsideLowGroup.StatusCode);
    }

    [Fact]
    public async Task A_trusted_proxy_that_names_no_client_is_never_the_lan()
    {
        // The proxy (loopback) is on this app's LAN list; without a usable X-Forwarded-For the client is unknown.
        using var noForwardedFor = await SendAsync("lanproxy.example.com", "/", from: Proxy, clientIp: null);
        using var unusable = await SendAsync("lanproxy.example.com", "/", from: Proxy, clientIp: null, headers: [("X-Forwarded-For", "unknown")]);
        using var named = await SendAsync("lanproxy.example.com", "/", from: Proxy, clientIp: "192.168.0.10");

        Assert.Equal(HttpStatusCode.Unauthorized, noForwardedFor.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unusable.StatusCode);
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
    }

    [Theory]
    [InlineData("/public", HttpStatusCode.OK)]
    [InlineData("/administrator", HttpStatusCode.OK)]
    [InlineData("/admin", HttpStatusCode.Unauthorized)]
    [InlineData("/admin/users?x=1", HttpStatusCode.Unauthorized)]
    [InlineData("/ADMIN/users", HttpStatusCode.Unauthorized)]
    [InlineData("/admin%2Fusers", HttpStatusCode.Unauthorized)]
    [InlineData("/public/..%2Fadmin", HttpStatusCode.Unauthorized)]
    [InlineData("/admin;jsessionid=1", HttpStatusCode.Unauthorized)]
    [InlineData("/admin./x", HttpStatusCode.Unauthorized)]
    public async Task Paths_mode_protects_the_listed_prefixes_and_anything_ambiguous(string path, HttpStatusCode expected)
    {
        using var response = await SendAsync("paths.example.com", path);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Maintenance_and_an_unreachable_backend_show_homeport_pages()
    {
        var session = await SessionCookieAsync(await AddUserAsync("maint", GroupLevels.Admin));

        using var maintenance = await SendAsync("maint.example.com", "/", session, html: true);
        using var down = await SendAsync("down.example.com", "/", session, html: true);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, maintenance.StatusCode);
        Assert.Contains("Back at &lt;noon&gt;", await maintenance.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        // The portal shows apps in iframe tabs, so its own origin (and only it) may frame these pages.
        Assert.Contains($"frame-ancestors 'self' {GateFixture.PublicUrl};", string.Join(",", maintenance.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains($"frame-ancestors 'self' {GateFixture.PublicUrl};", string.Join(",", down.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Contains("App unavailable", await down.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.True(down.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Signing_out_or_revoking_applies_at_once()
    {
        var signedOut = await AddUserAsync("bye", GroupLevels.User);
        var revoked = await AddUserAsync("revoked", GroupLevels.User);
        var signedOutCookie = await SessionCookieAsync(signedOut);
        var revokedCookie = await SessionCookieAsync(revoked);
        using var before = await SendAsync("sonarr.example.com", "/", signedOutCookie);
        using var warm = await SendAsync("sonarr.example.com", "/", revokedCookie);

        (await SendRawAsync("/test/signout", signedOutCookie)).Dispose();
        await WithScopeAsync(s => HomePort.Web.Users.UserRules.RevokeSessionsAsync(s.GetRequiredService<HomePortDb>(), revoked.Id, fixture.Clock.GetUtcNow().UtcDateTime, Cancel));
        using var afterSignOut = await SendAsync("sonarr.example.com", "/", signedOutCookie);
        using var afterRevoke = await SendAsync("sonarr.example.com", "/", revokedCookie);

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterSignOut.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task Apps_that_read_the_organizr_cookie_can_get_it_and_preserve_host_can_be_off()
    {
        var session = await SessionCookieAsync(await AddUserAsync("sso", GroupLevels.User));
        var compatName = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));

        using var sso = await SendAsync("sso.example.com", "/", $"{session}; {compatName}=c; jellyfin_credentials=y; {HostCookie}=z");
        using var rewritten = await SendAsync("rewrite.example.com", "/", session);

        // jellyfin_credentials only goes to Jellyfin's own host.
        Assert.Equal($"{compatName}=c", EchoHeader(await EchoAsync(sso), "cookie"));
        Assert.Equal(new Uri(fixture.Backend.Url).Authority, EchoHeader(await EchoAsync(rewritten), "host"));
        Assert.Equal("rewrite.example.com", EchoHeader(await EchoAsync(rewritten), "x-forwarded-host"));
    }

    [Fact]
    public async Task Hosts_that_are_disabled_or_not_gated_are_homeport_as_usual()
    {
        using var disabled = await SendAsync("off.example.com", "/healthz");
        using var portal = await SendAsync("portal.example.com", "/healthz");

        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("Healthy", await disabled.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("Healthy", await portal.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_host_cookie_only_counts_at_the_host_it_was_issued_for()
    {
        var user = await AddUserAsync("iso-moved", GroupLevels.User);
        await SessionCookieAsync(user);
        var sessionId = await SessionIdAsync(user);
        var app = fixture.Factory.Services.GetRequiredService<GateConfig>().Routes.Single(route => route.Host == "iso.example.com").Id;
        var protector = fixture.Factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Gate.HostCookie");
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string Cookie(string host) => protector.Protect(string.Join('|', app.ToString(System.Globalization.CultureInfo.InvariantCulture), host, sessionId, expires));

        // The same app at another name (moved from the tab editor): a cookie from its old name lets nobody in.
        using var here = await SendAsync("iso.example.com", "/", $"{HostCookie}={Cookie("iso.example.com")}");
        using var moved = await SendAsync("iso.example.com", "/", $"{HostCookie}={Cookie("old-iso.example.com")}");

        Assert.Equal(user.Username, EchoHeader(await EchoAsync(here), "remote-user"));
        Assert.Equal(HttpStatusCode.Unauthorized, moved.StatusCode);
    }

    [Fact]
    public async Task The_host_only_cookie_handshake_signs_a_browser_in_on_the_apps_own_host()
    {
        var user = await AddUserAsync("iso", GroupLevels.User);
        var session = await SessionCookieAsync(user);

        // The portal's shared cookie isn't enough for a host-only app.
        using var start = await SendAsync("iso.example.com", "/calendar?week=2", session, html: true);
        var handshake = start.Headers.Location!;
        var state = SetCookie(start, StateCookie);
        using var issued = await SendRawAsync(handshake.PathAndQuery, session);
        var callback = issued.Headers.Location!;
        using var redeemed = await SendAsync("iso.example.com", callback.PathAndQuery, $"{StateCookie}={state}");
        var hostCookie = SetCookie(redeemed, HostCookie);
        using var inside = await SendAsync("iso.example.com", "/calendar?week=2", $"{HostCookie}={hostCookie}");
        using var otherApp = await SendAsync("iso2.example.com", "/", $"{HostCookie}={hostCookie}");
        // A sibling subdomain can set a Domain cookie under the plain name, never under __Host-; the plain name means nothing here.
        using var planted = await SendAsync("iso.example.com", "/", $"{GateHandshake.HostCookie}={hostCookie}");
        // Request.Cookies would match these ignoring case; only the exact name counts, and two candidates mean nobody.
        using var otherCase = await SendAsync("iso.example.com", "/", $"__HOST-homeport_gate={hostCookie}");
        using var caseDuplicate = await SendAsync("iso.example.com", "/", $"{HostCookie}={hostCookie}; __HOST-homeport_gate=planted");
        using var plantedFirst = await SendAsync("iso.example.com", "/", $"__host-homeport_gate=planted; {HostCookie}={hostCookie}");
        using var exactDuplicate = await SendAsync("iso.example.com", "/", $"{HostCookie}={hostCookie}; {HostCookie}={hostCookie}");

        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal($"{GateFixture.PublicUrl}{GateHandshake.PortalPath}", handshake.GetLeftPart(UriPartial.Path));
        Assert.Equal("/", CookieAttribute(start, StateCookie, "path"));
        Assert.NotNull(CookieAttribute(start, StateCookie, "secure"));
        Assert.Equal(HttpStatusCode.Redirect, issued.StatusCode);
        Assert.Equal($"https://iso.example.com{GateMiddleware.HandshakePath}", callback.GetLeftPart(UriPartial.Path));
        Assert.DoesNotContain(await SessionIdAsync(user), callback.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, redeemed.StatusCode);
        Assert.Equal("/calendar?week=2", redeemed.Headers.Location?.OriginalString);
        var setCookie = Assert.Single(SigninFixture.SetCookies(redeemed), c => c.StartsWith(HostCookie + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Equal(user.Username, EchoHeader(await EchoAsync(inside), "remote-user"));
        Assert.Null(EchoHeader(await EchoAsync(inside), "cookie"));
        Assert.Equal(HttpStatusCode.Unauthorized, otherApp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, planted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherCase.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, caseDuplicate.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, plantedFirst.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, exactDuplicate.StatusCode);

        // The host cookie ends with the session.
        await WithScopeAsync(s => HomePort.Web.Users.UserRules.RevokeSessionsAsync(s.GetRequiredService<HomePortDb>(), user.Id, fixture.Clock.GetUtcNow().UtcDateTime, Cancel));
        using var afterRevoke = await SendAsync("iso.example.com", "/", $"{HostCookie}={hostCookie}");
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task The_handshake_always_returns_to_homeports_own_port()
    {
        var session = await SessionCookieAsync(await AddUserAsync("port", GroupLevels.User));

        // Neither the port the browser used nor one a hand-built link names decides where the code goes.
        using var start = await SendAsync("iso.example.com:8443", "/calendar?week=2", html: true);
        using var issued = await SendRawAsync(start.Headers.Location!.PathAndQuery, session);
        var forged = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Headers.Location!.Query)
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        forged["rd"] = "https://iso.example.com:9999/x";
        using var forgedIssued = await SendRawAsync(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(GateHandshake.PortalPath, forged), session);

        Assert.Equal($"https://iso.example.com{GateMiddleware.HandshakePath}", issued.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal("/calendar?week=2", Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(issued.Headers.Location.Query)["rd"].ToString());
        Assert.Equal($"https://iso.example.com{GateMiddleware.HandshakePath}", forgedIssued.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal("/x", Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(forgedIssued.Headers.Location.Query)["rd"].ToString());
    }
    [Fact]
    public async Task Handshake_codes_are_single_use_short_lived_and_bound_to_the_app_and_the_browser()
    {
        var session = await SessionCookieAsync(await AddUserAsync("codes", GroupLevels.User));

        var (code, state) = await NewCodeAsync(session);
        using var wrongState = await RedeemAsync("iso.example.com", code, "not-the-state");
        var redeem = $"{GateMiddleware.HandshakePath}?code={Uri.EscapeDataString(code)}&rd=/";
        using var plantedState = await SendAsync("iso.example.com", redeem, $"{GateHandshake.StateCookie}={state}");
        using var otherCaseState = await SendAsync("iso.example.com", redeem, $"__HOST-homeport_gate_state={state}");
        using var duplicateState = await SendAsync("iso.example.com", redeem, $"{StateCookie}={state}; __HOST-homeport_gate_state={state}");
        using var otherHost = await RedeemAsync("iso2.example.com", code, state);
        using var first = await RedeemAsync("iso.example.com", code, state);
        using var replay = await RedeemAsync("iso.example.com", code, state);
        var (late, lateState) = await NewCodeAsync(session);
        fixture.Clock.Advance(GateHandshake.CodeLifetime + TimeSpan.FromSeconds(1));
        using var expired = await RedeemAsync("iso.example.com", late, lateState);
        using var garbage = await RedeemAsync("iso.example.com", "garbage", state);
        using var notHostOnly = await RedeemAsync("sonarr.example.com", code, state);

        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, plantedState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, otherCaseState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, otherHost.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Null(SigninFixture.FindCookie(replay, HostCookie));
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notHostOnly.StatusCode);
    }

    [Fact]
    public async Task Handshake_return_urls_never_leave_the_apps_host()
    {
        var session = await SessionCookieAsync(await AddUserAsync("redirects", GroupLevels.User));
        var app = fixture.Apps["iso.example.com"];
        var state = new string('a', 43);

        async Task<string?> IssuedRdAsync(string rd)
        {
            using var issued = await SendRawAsync($"{GateHandshake.PortalPath}?app={app}&state={state}&rd={Uri.EscapeDataString(rd)}", session);
            return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["rd"].ToString();
        }

        Assert.Equal("/x?y=1", await IssuedRdAsync("https://iso.example.com/x?y=1"));
        Assert.Equal("/", await IssuedRdAsync("https://evil.example/x"));
        Assert.Equal("/", await IssuedRdAsync("https://iso.example.com.evil.example/x"));
        Assert.Equal("/", await IssuedRdAsync("https://me@iso.example.com/x"));
        Assert.Equal("/", await IssuedRdAsync("javascript:alert(1)"));

        foreach (var rd in new[] { "//evil.example/x", "/\\evil.example", "https://evil.example/" })
        {
            var (code, codeState) = await NewCodeAsync(session);
            using var redeemed = await RedeemAsync("iso.example.com", code, codeState, rd);
            Assert.Equal("/", redeemed.Headers.Location?.OriginalString);
        }

        using var guest = await SendRawAsync($"{GateHandshake.PortalPath}?app={app}&state={state}&rd=x");
        using var unknownApp = await SendRawAsync($"{GateHandshake.PortalPath}?app={fixture.Apps["sonarr.example.com"]}&state={state}", session);
        using var embedded = await SendRawAsync($"{GateHandshake.PortalPath}?app={app}&state={state}", session, ("Sec-Fetch-Mode", "no-cors"));
        Assert.Equal($"/signin?rd={Uri.EscapeDataString($"{GateHandshake.PortalPath}?app={app}&state={state}&rd=x")}", guest.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, unknownApp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, embedded.StatusCode);
    }

    [Fact]
    public async Task The_health_check_tells_reachable_backends_from_unreachable_ones()
    {
        var health = Factory.Services.GetRequiredService<GateHealth>();

        await health.CheckAllAsync(Cancel);

        Assert.True(health.Status(fixture.Apps["sonarr.example.com"])?.Up);
        Assert.Equal(200, health.Status(fixture.Apps["sonarr.example.com"])?.StatusCode);
        Assert.False(health.Status(fixture.Apps["down.example.com"])?.Up);
        Assert.Null(health.Status(fixture.Apps["off.example.com"]));
    }

    [Fact]
    public async Task Tabs_on_gated_hosts_answer_from_the_gates_health_check()
    {
        Tab[] tabs =
        [
            new() { Name = "Gated up", Url = "https://sonarr.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
            new() { Name = "Gated down", Url = "https://down.example.com/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User },
        ];
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(tabs);
            await db.SaveChangesAsync(Cancel);
        });
        await Factory.Services.GetRequiredService<GateHealth>().CheckAllAsync(Cancel);
        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("gate-reach", GroupLevels.User));

        // Neither host resolves here, so "up" can only come from the gate's own check of its backend.
        var up = await client.GetStringAsync(new Uri(TabsEndpoints.ReachablePath(tabs[0].Id), UriKind.Relative), Cancel);
        var down = await client.GetStringAsync(new Uri(TabsEndpoints.ReachablePath(tabs[1].Id), UriKind.Relative), Cancel);

        Assert.Equal("{\"state\":\"up\"}", up);
        Assert.Equal("{\"state\":\"down\"}", down);
    }

    [Fact]
    public async Task Tabs_that_ask_for_it_show_the_gates_health_check_in_the_menu()
    {
        static Tab New(string name, string url, bool ping = true, int group = GroupLevels.User, TabType type = TabType.NewWindow) =>
            new() { Name = name, Url = url, Type = type, Enabled = true, GroupId = group, Ping = ping, PingUrl = "http://127.0.0.1:9/" };
        var up = New("Dot up", "https://sonarr.example.com/deep/link", type: TabType.Iframe);
        var down = New("Dot down", "https://down.example.com/");
        var off = New("Dot off", "https://sonarr.example.com/", ping: false);
        var elsewhere = New("Dot elsewhere", "https://elsewhere.example.net/");
        var disabled = New("Dot disabled app", "https://off.example.com/");
        var admins = New("Dot admins", "https://sonarr.example.com/", group: GroupLevels.Admin);
        // Another port or scheme on a gated host is another service, which nothing checks.
        var port = New("Dot port", "https://sonarr.example.com:5001/");
        var scheme = New("Dot scheme", "http://sonarr.example.com/");
        // The tab is open to more people than the gate lets in: an app for admins, and one that skips sign-in on the LAN only.
        var refused = New("Dot refused", "https://admin.example.com/", group: GroupLevels.Guest);
        var offLan = New("Dot off the LAN", "https://lan.example.com/", group: GroupLevels.Guest);
        var open = New("Dot open path", "https://paths.example.com/", group: GroupLevels.Guest);
        var closed = New("Dot closed path", "https://paths.example.com/admin", group: GroupLevels.Guest);
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(up, down, off, elsewhere, disabled, admins, port, scheme, refused, offLan, open, closed);
            await db.SaveChangesAsync(Cancel);
        });
        await Factory.Services.GetRequiredService<GateHealth>().CheckAllAsync(Cancel);
        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("gate-dots", GroupLevels.User));

        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var states = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Cancel));
        using var guest = Factory.CreateClient();
        var guestStates = await guest.GetStringAsync(new Uri(TabsEndpoints.HealthPath, UriKind.Relative), Cancel);

        Assert.Contains($"data-hp-health=\"{up.Id}\" data-health=\"up\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-hp-health=\"{down.Id}\" data-health=\"down\"", page, StringComparison.Ordinal);
        Assert.Contains(">(up)</span>", page, StringComparison.Ordinal);
        Assert.Contains(">(down)</span>", page, StringComparison.Ordinal);
        Assert.Equal("up", states.RootElement.GetProperty(Id(up)).GetString());
        Assert.Equal("down", states.RootElement.GetProperty(Id(down)).GetString());
        // Turned off on Admin > Gate: nothing checks it, and the menu says it's off.
        Assert.Contains($"data-hp-health=\"{disabled.Id}\" data-health=\"disabled\"", page, StringComparison.Ordinal);
        Assert.Equal("disabled", states.RootElement.GetProperty(Id(disabled)).GetString());
        foreach (var none in new[] { off, elsewhere, admins, port, scheme, refused, offLan })
        {
            Assert.DoesNotContain($"data-hp-health=\"{none.Id}\"", page, StringComparison.Ordinal);
            Assert.False(states.RootElement.TryGetProperty(Id(none), out _));
        }

        Assert.Equal("up", states.RootElement.GetProperty(Id(closed)).GetString());
        Assert.Equal($"{{\"{Id(open)}\":\"up\"}}", guestStates);
        using var home = await SendAsync(new Uri(GateFixture.PublicUrl).Host, TabsEndpoints.HealthPath, clientIp: "192.168.0.10");
        Assert.Contains($"\"{Id(offLan)}\":\"up\"", await home.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        static string Id(Tab tab) => tab.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<(string Code, string State)> NewCodeAsync(string session)
    {
        using var start = await SendAsync("iso.example.com", "/", html: true);
        var state = SetCookie(start, StateCookie);
        using var issued = await SendRawAsync(start.Headers.Location!.PathAndQuery, session);
        var code = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["code"].ToString();
        return (code, state);
    }

    private Task<HttpResponseMessage> RedeemAsync(string host, string code, string state, string rd = "/") =>
        SendAsync(host, $"{GateMiddleware.HandshakePath}?code={Uri.EscapeDataString(code)}&rd={Uri.EscapeDataString(rd)}", $"{StateCookie}={state}");

    private Task<string> SessionIdAsync(User user) =>
        WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.Where(x => x.UserId == user.Id).Select(x => x.Id).FirstAsync(Cancel));

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie = null, bool html = false, string? from = Proxy,
        string? clientIp = ClientIp, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd(html ? "text/html,application/xhtml+xml" : "application/json");
        if (from is not null)
        {
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
        }

        if (clientIp is not null)
        {
            request.Headers.Add("X-Forwarded-For", clientIp);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    /// <summary>A request to HomePort itself (the test server's own host).</summary>
    private async Task<HttpResponseMessage> SendRawAsync(string pathAndQuery, string? cookie = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.Relative));
        // The portal's own host (its https public URL), where the browser sends HomePort's __Host- session cookie.
        request.Headers.Host = new Uri(GateFixture.PublicUrl).Host;
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> EchoAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    private static string? EchoHeader(JsonElement echo, string name) =>
        echo.GetProperty("headers").TryGetProperty(name, out var value) ? value.GetString() : null;

    private static string SetCookie(HttpResponseMessage response, string name) =>
        SigninFixture.SetCookies(response).Select(c => c.Split(';')[0].Split('=', 2)).Single(pair => pair[0] == name)[1];

    private static string? CookieAttribute(HttpResponseMessage response, string name, string attribute) =>
        SigninFixture.SetCookies(response).Where(c => c.StartsWith(name + "=", StringComparison.Ordinal))
            .SelectMany(c => c.Split(';').Skip(1).Select(part => part.Trim().Split('=', 2)))
            .Where(pair => pair[0].Equals(attribute, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Length > 1 ? pair[1] : string.Empty)
            .FirstOrDefault();

    private async Task<string> SessionCookieAsync(User user)
    {
        using var response = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        // As an https browser sends it to the gate (the gate's requests come with X-Forwarded-Proto: https).
        return $"{SessionCookie.SecureName}={SetCookie(response, AuthSetup.CookieName)}";
    }

    private async Task<User> AddUserAsync(string prefix, int groupId, string? email = null, string? password = null)
    {
        User user = null!;
        await Factory.UpdateAsync(async db =>
        {
            user = new User { Username = $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)], Email = email, GroupId = groupId, Created = DateTime.UtcNow };
            if (password is not null)
            {
                user.PasswordHash = LocalPasswords.Hash(user, password);
            }

            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        return user;
    }

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}
