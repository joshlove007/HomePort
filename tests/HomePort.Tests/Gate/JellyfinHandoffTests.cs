using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Sso;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// Jellyfin's single sign-on, reached directly or through the built-in gate in open mode (docs/sso.md). HomePort at
/// portal.example.test with the cookie domain .example.test; Jellyfin's public address is a gated app in open mode.
/// </summary>
public sealed class JellyfinHandoffFixture : IAsyncLifetime
{
    public const string PortalHost = "portal.example.test";
    public const string JellyfinHost = "jellyfin.example.test";
    public const string OtherHost = "sonarr.example.test";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    internal FakeApp Jellyfin { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", $"https://{PortalHost}"), ("HomePort:CookieDomain", ".example.test")],
            ConfigureServices = services => SsoFixture.Route(services, SsoHttp.Jellyfin, Jellyfin),
        };
        var tokens = 0;
        Jellyfin.On("POST /Users/AuthenticateByName", _ => FakeApp.Json(
            $$"""{"User":{"Id":"u-alice","Name":"alice"},"AccessToken":"token-{{Interlocked.Increment(ref tokens)}}","ServerId":"server-1"}"""));
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            await settings.SaveAsync(JellyfinSsoSettings.Section, new JellyfinSsoSettings { Enabled = true, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{JellyfinHost}/" });
            db.GatedApps.AddRange(
                new GatedApp { Host = JellyfinHost, BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open },
                new GatedApp { Host = OtherHost, BackendUrl = Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.AnySignedIn });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class JellyfinHandoffTests(JellyfinHandoffFixture fixture) : IClassFixture<JellyfinHandoffFixture>
{
    private const string AliceCredentials = """{"Servers":[{"ManualAddress":"https://jellyfin.example.test","Id":"server-1","UserId":"u-alice","AccessToken":"token-""";
    private const string Handoff = "__Host-" + JellyfinHandoff.HandoffCookie;
    private const string Binding = "__Host-" + JellyfinHandoff.BindingCookie;
    private const string State = "__Host-" + JellyfinHandshake.StateCookie;
    private const string Credentials = JellyfinSso.CredentialsCookie;

    private static readonly (string, string)[] Navigation = [("Accept", "text/html"), ("Sec-Fetch-Mode", "navigate"), ("Sec-Fetch-Dest", "document")];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sign_in_writes_the_shared_cookie_for_the_direct_route_even_while_jellyfin_is_gated()
    {
        var signIn = await SignInAsync();

        var shared = Assert.Single(signIn.SetCookies, c => c.StartsWith(Credentials + "=", StringComparison.Ordinal) && c.Contains("domain=.example.test", StringComparison.Ordinal));
        Assert.StartsWith(AliceCredentials, Uri.UnescapeDataString(ValueOf(shared)), StringComparison.Ordinal);
        Assert.DoesNotContain("httponly", shared, StringComparison.Ordinal);

        // The copy for the gate's hand-off stays on HomePort's host: HttpOnly, encrypted.
        var handoff = Assert.Single(signIn.SetCookies, c => c.StartsWith(Handoff + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("token-", Uri.UnescapeDataString(ValueOf(handoff)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_direct_jellyfin_keeps_its_shared_plugin_cookie()
    {
        await SaveJellyfinAsync(enabled: true, host: "direct.example.test");
        try
        {
            var signIn = await SignInAsync();
            var shared = Assert.Single(signIn.SetCookies, c => c.StartsWith(Credentials + "=", StringComparison.Ordinal) && c.Contains("domain=.example.test", StringComparison.Ordinal));
            Assert.Contains("domain=.example.test", shared, StringComparison.Ordinal);
            Assert.DoesNotContain("httponly", shared, StringComparison.Ordinal);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task Dock_distinguishes_the_shared_cookie_from_the_gated_handoff()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var cookies = await HomePort.Web.Dock.DockSites.ReachingCookiesAsync(scope.ServiceProvider, "ship.example.test", Ct);
        var gated = Assert.Single(cookies, c => c.Name == Credentials);
        Assert.Contains("shared for direct access", gated.What, StringComparison.Ordinal);
        Assert.Contains("gate's hand-off itself is host-only", gated.What, StringComparison.Ordinal);
        await SaveJellyfinAsync(enabled: true, host: "direct.example.test");
        try
        {
            cookies = await HomePort.Web.Dock.DockSites.ReachingCookiesAsync(scope.ServiceProvider, "ship.example.test", Ct);
            var direct = Assert.Single(cookies, c => c.Name == Credentials);
            Assert.Equal("people's Jellyfin sign-in", direct.What);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task A_signed_in_browser_opening_jellyfin_through_the_gate_gets_its_credentials_by_a_round_trip_to_homeport()
    {
        var signIn = await SignInAsync();

        // 1. Jellyfin's web page without credentials: off to HomePort's host, with a state cookie on Jellyfin's.
        using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", headers: Navigation);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var toPortal = start.Headers.Location!;
        Assert.Equal($"https://{JellyfinHandoffFixture.PortalHost}{JellyfinHandshake.PortalPath}", toPortal.GetLeftPart(UriPartial.Path));
        var state = SetCookie(start, State);
        Assert.Contains("httponly", state, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", state, StringComparison.Ordinal);

        // 2. HomePort's host knows the session and sends a one-time code back, to Jellyfin's host only.
        using var issued = await PortalAsync(toPortal.PathAndQuery, $"{signIn.Session}; {signIn.Handoff}");
        Assert.Equal(HttpStatusCode.Redirect, issued.StatusCode);
        var back = issued.Headers.Location!;
        Assert.Equal($"https://{JellyfinHandoffFixture.JellyfinHost}{JellyfinHandshake.CallbackPath}", back.GetLeftPart(UriPartial.Path));
        Assert.Equal("/web/", QueryHelpers.ParseQuery(back.Query)["rd"].ToString());
        Assert.DoesNotContain(signIn.Session.Split('=', 2)[1], back.OriginalString, StringComparison.Ordinal);
        Assert.DoesNotContain("token-", Uri.UnescapeDataString(back.OriginalString), StringComparison.Ordinal);

        // 3. Jellyfin's host redeems it: a host-only, readable jellyfin_credentials for the plugin, bound to the session.
        var stateCookie = $"{State}={ValueOf(state)}";
        using var redeemed = await SendAsync(JellyfinHandoffFixture.JellyfinHost, back.PathAndQuery, stateCookie, Navigation);
        Assert.Equal(HttpStatusCode.Redirect, redeemed.StatusCode);
        Assert.Equal("/web/", redeemed.Headers.Location!.OriginalString);
        var credentials = SetCookie(redeemed, Credentials);
        Assert.StartsWith(AliceCredentials, Uri.UnescapeDataString(ValueOf(credentials)), StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", credentials, StringComparison.Ordinal);
        Assert.DoesNotContain("httponly", credentials, StringComparison.Ordinal);
        Assert.Contains("samesite=lax", credentials, StringComparison.Ordinal);
        var binding = SetCookie(redeemed, Binding);
        Assert.Contains("httponly", binding, StringComparison.Ordinal);

        // The code works once.
        using var replay = await SendAsync(JellyfinHandoffFixture.JellyfinHost, back.PathAndQuery, stateCookie, Navigation);
        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.DoesNotContain(SigninFixture.SetCookies(replay), c => c.StartsWith(Credentials + "=", StringComparison.Ordinal));

        // 4. The page now loads with them; HomePort's cookies never reach Jellyfin, and open mode names nobody.
        using var page = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/",
            $"{stateCookie}; {Credentials}={ValueOf(credentials)}; {Binding}={ValueOf(binding)}; app=1", Navigation);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Empty(SigninFixture.SetCookies(page));
        var echo = await EchoAsync(page);
        Assert.Equal($"{Credentials}={ValueOf(credentials)}; app=1", EchoHeader(echo, "cookie"));
        Assert.Null(EchoHeader(echo, "remote-user"));
    }

    [Fact]
    public async Task Someone_not_signed_in_to_homeport_comes_straight_back_to_jellyfins_own_sign_in_without_a_loop()
    {
        using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/index.html", headers: Navigation);
        var stateCookie = $"{State}={ValueOf(SetCookie(start, State))}";

        // HomePort never asks them to sign in: it sends them back without a code.
        using var issued = await PortalAsync(start.Headers.Location!.PathAndQuery);
        var back = issued.Headers.Location!;
        Assert.Equal($"https://{JellyfinHandoffFixture.JellyfinHost}{JellyfinHandshake.CallbackPath}", back.GetLeftPart(UriPartial.Path));
        Assert.False(QueryHelpers.ParseQuery(back.Query).ContainsKey("code"));

        using var redeemed = await SendAsync(JellyfinHandoffFixture.JellyfinHost, back.PathAndQuery, stateCookie, Navigation);
        Assert.Equal("/web/index.html", redeemed.Headers.Location!.OriginalString);
        Assert.DoesNotContain(SigninFixture.SetCookies(redeemed), c => c.StartsWith(Credentials + "=", StringComparison.Ordinal));

        // Back on the page, the state cookie stops a second round trip: Jellyfin's own sign-in page.
        using var page = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/index.html", stateCookie, Navigation);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        // A browser that kept no state cookie gets a marker in the address instead, which stops it the same way.
        using var noCookies = await SendAsync(JellyfinHandoffFixture.JellyfinHost, back.PathAndQuery, headers: Navigation);
        var marked = noCookies.Headers.Location!.OriginalString;
        Assert.Equal($"/web/index.html?{JellyfinHandshake.NoRetryParameter}=off", marked);
        using var markedPage = await SendAsync(JellyfinHandoffFixture.JellyfinHost, marked, headers: Navigation);
        Assert.Equal(HttpStatusCode.OK, markedPage.StatusCode);
    }

    [Fact]
    public async Task Native_apps_and_api_calls_are_never_redirected()
    {
        // A phone or TV app: its own token header, no cookies, not a page navigation.
        (string, string)[] app = [("X-Emby-Authorization", "MediaBrowser Client=\"Android TV\", Device=\"Shield\", DeviceId=\"x\", Version=\"1\"")];
        using var info = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/System/Info/Public", headers: app);
        using var web = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", headers: app);
        // An Android app's web view, even when it navigates.
        using var webView = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", headers: [.. Navigation, ("X-Requested-With", "org.jellyfin.mobile")]);
        // The web client's own calls and files.
        using var script = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/main.js", headers: [("Sec-Fetch-Mode", "no-cors"), ("Sec-Fetch-Dest", "script")]);

        foreach (var response in new[] { info, web, webView, script })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(SigninFixture.SetCookies(response));
        }
    }

    [Fact]
    public async Task The_web_page_under_a_base_path_hands_off_and_cleans_up_at_that_path()
    {
        await SaveJellyfinAsync(enabled: true, path: "/jellyfin");
        try
        {
            using var root = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", headers: Navigation);
            Assert.Equal(HttpStatusCode.OK, root.StatusCode);
            using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/jellyfin/web/", headers: Navigation);
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            Assert.Equal("/jellyfin/web/", new Uri(QueryHelpers.ParseQuery(start.Headers.Location!.Query)["rd"].ToString()).AbsolutePath);
            using var issued = await PortalAsync(start.Headers.Location.PathAndQuery);
            Assert.Equal("/jellyfin/web/", QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["rd"].ToString());
            using var stale = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/jellyfin/web/", $"{Credentials}=stale", Navigation);
            AssertHostOnlyCookieDeleted(stale);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task An_escaped_base_path_matches_the_decoded_browser_request()
    {
        await SaveJellyfinAsync(enabled: true, path: "/media%20room");
        try
        {
            using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/media%20room/web/", headers: Navigation);
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            Assert.Equal("/media%20room/web/", new Uri(QueryHelpers.ParseQuery(start.Headers.Location!.Query)["rd"].ToString()).AbsolutePath);
            using var stale = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/media%20room/web/", $"{Credentials}=stale", Navigation);
            AssertHostOnlyCookieDeleted(stale);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Theory]
    [InlineData(true, true, "text/html", "", "", true)]
    [InlineData(true, false, "text/html", "", "", true)]
    [InlineData(true, false, "text/html", "no-cors", "", false)]
    [InlineData(true, false, "text/html", "", "script", false)]
    [InlineData(true, false, "application/json", "", "", false)]
    [InlineData(false, false, "text/html", "", "", false)]
    public void Navigation_on_plain_http_may_omit_fetch_metadata(bool plain, bool headers, string accept, string mode, string destination, bool expected)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.RequestServices = fixture.Factory.Services;
        http.Request.Scheme = plain ? "http" : "https";
        http.Request.Method = "GET";
        http.Request.Path = "/web/";
        http.Request.Headers.Accept = accept;
        if (headers)
        {
            http.Request.Headers["Sec-Fetch-Mode"] = "navigate";
            http.Request.Headers["Sec-Fetch-Dest"] = "document";
        }
        else
        {
            http.Request.Headers["Sec-Fetch-Mode"] = mode;
            http.Request.Headers["Sec-Fetch-Dest"] = destination;
        }

        var route = fixture.Factory.Services.GetRequiredService<GateConfig>().Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!;
        Assert.Equal(expected, JellyfinHandshake.ShouldStart(http, route));
    }

    [Fact]
    public async Task A_jellyfin_cookie_the_browser_already_has_is_kept_and_passed_on()
    {
        // The parent-domain cookie a sign-in wrote: not the gate's to judge.
        const string Existing = $"{Credentials}=%7B%22Servers%22%3A%5B%5D%7D";

        using var call = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/Users/Me", Existing);
        using var page = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", Existing, Navigation);

        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        Assert.Empty(SigninFixture.SetCookies(call));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(Existing, EchoHeader(await EchoAsync(page), "cookie"));
        // On a page load only a host-only copy without a binding goes (one an older version's gate left, for a session
        // nobody can check now); that deletion can't touch a parent-domain cookie.
        var deleted = Assert.Single(SigninFixture.SetCookies(page));
        Assert.True(IsDeletion(deleted), deleted);
        Assert.StartsWith(Credentials + "=", deleted, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", deleted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handed_over_cookie_goes_once_its_session_ends_or_a_newer_sign_in_replaced_it()
    {
        var (session, credentials, binding) = await HandOverAsync();
        var handedOver = $"{Credentials}={credentials}; {Binding}={binding}";

        // Still valid: kept, on page loads and the web client's calls alike.
        using var kept = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/Users/Me", handedOver);
        Assert.Empty(SigninFixture.SetCookies(kept));

        // A newer sign-in put another jellyfin_credentials on the parent domain: the handed-over copy would shadow it.
        using var superseded = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", $"{handedOver}; {Credentials}=newer", Navigation);
        Assert.Equal(HttpStatusCode.OK, superseded.StatusCode);
        AssertHostOnlyCopyDeleted(superseded);

        // Forged or unreadable binding: HomePort can't vouch for that copy any more.
        using var forged = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/Users/Me", $"{Credentials}={credentials}; {Binding}=forged");
        AssertHostOnlyCopyDeleted(forged);

        // The session ends (signed out everywhere): the next request takes the copy back, so the plugin drops that session.
        await fixture.Factory.UpdateAsync(async db =>
        {
            await db.Sessions.Where(s => s.Id == session).ExecuteDeleteAsync(Ct);
            db.AccessChanged();
        });
        using var ended = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/Users/Me", handedOver);
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        AssertHostOnlyCopyDeleted(ended);
    }

    [Fact]
    public async Task When_someone_else_signs_in_to_homeport_the_next_page_load_checks_whose_copy_it_is()
    {
        var (_, credentials, binding) = await HandOverAsync();
        var handedOver = $"{Credentials}={credentials}; {Binding}={binding}";

        // The page with only a handed-over copy goes round once more: its owner may have changed meanwhile.
        using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", handedOver, Navigation);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal(JellyfinHandshake.PortalPath, start.Headers.Location!.AbsolutePath);
        Assert.DoesNotContain(SigninFixture.SetCookies(start), c => c.StartsWith(Credentials + "=", StringComparison.Ordinal));
        var stateCookie = $"{State}={ValueOf(SetCookie(start, State))}";

        // Bob signed in since (Alice's session is still active) and Jellyfin took his sign-in: his credentials replace hers.
        var bob = await SignInAsync();
        using var bobIssued = await PortalAsync(start.Headers.Location.PathAndQuery, $"{bob.Session}; {bob.Handoff}");
        using var bobRedeemed = await SendAsync(JellyfinHandoffFixture.JellyfinHost, bobIssued.Headers.Location!.PathAndQuery, $"{handedOver}; {stateCookie}", Navigation);
        Assert.NotEqual(credentials, ValueOf(SetCookie(bobRedeemed, Credentials)));

        // Carol signed in since without a Jellyfin hand-off: Alice's copy goes, and nothing replaces it.
        var carol = await SignInAsync();
        using var carolIssued = await PortalAsync(start.Headers.Location.PathAndQuery, carol.Session);
        Assert.False(QueryHelpers.ParseQuery(carolIssued.Headers.Location!.Query).ContainsKey("code"));
        using var carolBack = await SendAsync(JellyfinHandoffFixture.JellyfinHost, carolIssued.Headers.Location.PathAndQuery, $"{handedOver}; {stateCookie}", Navigation);
        Assert.Equal(HttpStatusCode.Redirect, carolBack.StatusCode);
        AssertHostOnlyCopyDeleted(carolBack);

        // A link someone else made (no matching state) deletes nothing.
        using var forgedBack = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{JellyfinHandshake.CallbackPath}?rd=/web/&state={new string('b', 43)}", $"{handedOver}; {stateCookie}", Navigation);
        Assert.Empty(SigninFixture.SetCookies(forgedBack));

        // Requests carrying a binding are never served from a cache, which would skip these checks.
        using var call = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/Users/Me", handedOver);
        Assert.Contains("private", call.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hand_off_saved_for_one_jellyfin_address_is_never_sent_to_another()
    {
        var signIn = await SignInAsync();
        await SaveJellyfinAsync(enabled: true, host: JellyfinHandoffFixture.OtherHost);
        try
        {
            using var issued = await PortalAsync($"{JellyfinHandshake.PortalPath}?app={await AppIdAsync(JellyfinHandoffFixture.OtherHost)}&state={new string('a', 43)}",
                $"{signIn.Session}; {signIn.Handoff}");

            Assert.Equal($"https://{JellyfinHandoffFixture.OtherHost}{JellyfinHandshake.CallbackPath}", issued.Headers.Location!.GetLeftPart(UriPartial.Path));
            Assert.False(QueryHelpers.ParseQuery(issued.Headers.Location.Query).ContainsKey("code"));
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task Turning_jellyfin_sso_off_takes_a_handed_over_cookie_back_and_starts_nothing()
    {
        var (_, credentials, binding) = await HandOverAsync();
        await SaveJellyfinAsync(enabled: false);
        try
        {
            using var response = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", $"{Credentials}={credentials}; {Binding}={binding}", Navigation);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertHostOnlyCopyDeleted(response);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }
    }

    [Fact]
    public async Task The_hand_off_only_ever_returns_to_jellyfins_own_host()
    {
        var signIn = await SignInAsync();
        var app = await AppIdAsync(JellyfinHandoffFixture.JellyfinHost);
        var state = new string('a', 43);

        using var evil = await PortalAsync($"{JellyfinHandshake.PortalPath}?app={app}&state={state}&rd={Uri.EscapeDataString("https://evil.example/x")}", signIn.Session);
        Assert.Equal($"https://{JellyfinHandoffFixture.JellyfinHost}{JellyfinHandshake.CallbackPath}", evil.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal("/", QueryHelpers.ParseQuery(evil.Headers.Location.Query)["rd"].ToString());

        // Not Jellyfin's app, or not a page navigation: nothing.
        using var other = await PortalAsync($"{JellyfinHandshake.PortalPath}?app={await AppIdAsync(JellyfinHandoffFixture.OtherHost)}&state={state}", signIn.Session);
        using var embedded = await PortalAsync($"{JellyfinHandshake.PortalPath}?app={app}&state={state}", signIn.Session, ("Sec-Fetch-Mode", "no-cors"));
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, embedded.StatusCode);

        // The way back only goes to a path on Jellyfin's host.
        foreach (var rd in new[] { "//evil.example/x", "/\\evil.example", "https://evil.example/" })
        {
            using var redeemed = await SendAsync(JellyfinHandoffFixture.JellyfinHost, $"{JellyfinHandshake.CallbackPath}?rd={Uri.EscapeDataString(rd)}", $"{State}={state}");
            Assert.Equal("/web/", redeemed.Headers.Location!.OriginalString);
        }

        // Another gated host has no hand-off, and never passes on or keeps a jellyfin_credentials.
        using var otherCallback = await SendAsync(JellyfinHandoffFixture.OtherHost, $"{JellyfinHandshake.CallbackPath}?rd=/", $"{signIn.Session}; {State}={state}");
        Assert.Equal(HttpStatusCode.NotFound, otherCallback.StatusCode);
    }

    [Fact]
    public async Task Turning_jellyfin_sso_off_through_the_config_api_reloads_the_gate()
    {
        var config = fixture.Factory.Services.GetRequiredService<GateConfig>();
        var user = await fixture.Factory.AddUserAsync(CompatCalls.Unique("jfadmin"), GroupLevels.Admin);
        using var admin = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri($"https://{JellyfinHandoffFixture.PortalHost}") });
        using (var signIn = await admin.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct))
        {
            signIn.EnsureSuccessStatusCode();
        }

        try
        {
            (await CompatCalls.PutAsync(admin, "/api/v2/config", new { ssoJellyfin = false })).AssertSuccess("Config items updated");
            Assert.False(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinSsoEnabled);

            (await CompatCalls.PutAsync(admin, "/api/v2/config", new { ssoJellyfin = true, jellyfinSSOURL = $"https://{JellyfinHandoffFixture.OtherHost}/" })).AssertSuccess("Config items updated");
            Assert.False(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinHost);
            Assert.True(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.OtherHost))!.JellyfinHost);
        }
        finally
        {
            await SaveJellyfinAsync(enabled: true);
        }

        Assert.True(config.Match(new Microsoft.AspNetCore.Http.HostString(JellyfinHandoffFixture.JellyfinHost))!.JellyfinSsoEnabled);
    }

    /// <summary>Signs in and runs the hand-off; returns the session id and the cookies Jellyfin's host got.</summary>
    private async Task<(string SessionId, string Credentials, string Binding)> HandOverAsync()
    {
        var signIn = await SignInAsync();
        using var start = await SendAsync(JellyfinHandoffFixture.JellyfinHost, "/web/", headers: Navigation);
        using var issued = await PortalAsync(start.Headers.Location!.PathAndQuery, $"{signIn.Session}; {signIn.Handoff}");
        using var redeemed = await SendAsync(JellyfinHandoffFixture.JellyfinHost, issued.Headers.Location!.PathAndQuery, $"{State}={ValueOf(SetCookie(start, State))}");
        return (signIn.SessionId, ValueOf(SetCookie(redeemed, Credentials)), ValueOf(SetCookie(redeemed, Binding)));
    }

    private static void AssertHostOnlyCopyDeleted(HttpResponseMessage response)
    {
        var set = SigninFixture.SetCookies(response).ToList();
        var credentials = Assert.Single(set, c => c.StartsWith(Credentials + "=", StringComparison.Ordinal));
        Assert.True(IsDeletion(credentials), credentials);
        Assert.DoesNotContain("domain=", credentials, StringComparison.Ordinal);
        Assert.True(IsDeletion(Assert.Single(set, c => c.StartsWith(Binding + "=", StringComparison.Ordinal))));
    }

    private async Task<int> AppIdAsync(string host)
    {
        var id = 0;
        await fixture.Factory.UpdateAsync(async db => id = await db.GatedApps.Where(a => a.Host == host).Select(a => a.Id).FirstAsync(Ct));
        return id;
    }

    private async Task SaveJellyfinAsync(bool enabled, string host = JellyfinHandoffFixture.JellyfinHost, string path = "")
    {
        await fixture.Factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(JellyfinSsoSettings.Section,
            new JellyfinSsoSettings { Enabled = enabled, Url = "http://jellyfin.test:8096", PublicUrl = $"https://{host}/{path.TrimStart('/')}" }, Ct));
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    private static void AssertHostOnlyCookieDeleted(HttpResponseMessage response)
    {
        var deleted = Assert.Single(SigninFixture.SetCookies(response), c => c.StartsWith(Credentials + "=", StringComparison.Ordinal));
        Assert.True(IsDeletion(deleted));
        Assert.DoesNotContain("domain=", deleted, StringComparison.Ordinal);
    }

    private async Task<(string Session, string Handoff, List<string> SetCookies, string SessionId)> SignInAsync()
    {
        var username = "alice-" + Guid.NewGuid().ToString("N")[..8];
        var user = new User { Username = username, GroupId = GroupLevels.User, Created = DateTime.UtcNow };
        user.PasswordHash = LocalPasswords.Hash(user, "alice-password");
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });

        using var browser = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri($"https://{JellyfinHandoffFixture.PortalHost}") });
        using var response = await SigninFixture.CompatLoginAsync(browser, SigninFixture.NewIp(), ("username", username), ("password", "alice-password"));
        response.EnsureSuccessStatusCode();
        var cookies = SigninFixture.SetCookies(response).ToList();
        var session = cookies.Select(c => c.Split(';')[0]).First(c => c.StartsWith(SessionCookie.SecureName + "=", StringComparison.Ordinal));
        var handoff = cookies.Select(c => c.Split(';')[0]).First(c => c.StartsWith(Handoff + "=", StringComparison.Ordinal));
        var sessionId = string.Empty;
        await fixture.Factory.UpdateAsync(async db => sessionId = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return (session, handoff, cookies, sessionId);
    }

    private async Task<HttpResponseMessage> PortalAsync(string pathAndQuery, string? cookie = null, params (string Name, string Value)[] headers)
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri($"https://{JellyfinHandoffFixture.PortalHost}") });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.Relative));
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string pathAndQuery, string? cookie = null, params (string Name, string Value)[] headers)
    {
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, Ct);
    }

    private static string SetCookie(HttpResponseMessage response, string name) =>
        Assert.Single(SigninFixture.SetCookies(response), c => c.StartsWith(name + "=", StringComparison.Ordinal) && !IsDeletion(c));

    private static string ValueOf(string setCookie) => setCookie.Split(';')[0].Split('=', 2)[1];

    private static bool IsDeletion(string setCookie) => setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.Ordinal);

    private static async Task<JsonElement> EchoAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static string? EchoHeader(JsonElement echo, string name) =>
        echo.GetProperty("headers").TryGetProperty(name, out var value) ? value.GetString() : null;
}
