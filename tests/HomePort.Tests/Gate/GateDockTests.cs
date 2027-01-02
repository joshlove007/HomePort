using System.Net;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

public sealed class GateDockTests
{
    private const string Portal = "https://portal.example.test";
    private const string App = "https://ship.example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_gate_answers_only_the_exact_snapshot_preflight_and_never_the_backend()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        using var status = await SendAsync(client, HttpMethod.Options, "/dock/status", origin: Portal, headers: "dock-request");
        Assert.Equal(HttpStatusCode.NoContent, status.StatusCode);
        Assert.Equal(Portal, status.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("true", status.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        Assert.Equal("GET", status.Headers.GetValues("Access-Control-Allow-Methods").Single());
        Assert.Equal("Dock-Request", status.Headers.GetValues("Access-Control-Allow-Headers").Single());
        Assert.Equal("Origin", status.Headers.Vary.Single());
        using var badge = await SendAsync(client, HttpMethod.Options, "/dock/badges", origin: Portal, headers: "DOCK-REQUEST");
        Assert.Equal(HttpStatusCode.NoContent, badge.StatusCode);
        using var wrong = await SendAsync(client, HttpMethod.Options, "/dock/status", origin: "https://other.example.test", headers: "dock-request");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.False(wrong.Headers.Contains("Access-Control-Allow-Origin"));
        using var extra = await SendAsync(client, HttpMethod.Options, "/dock/status", origin: Portal, headers: "dock-request, x-other");
        Assert.Equal(HttpStatusCode.Unauthorized, extra.StatusCode);
        using var query = await SendAsync(client, HttpMethod.Options, "/dock/status?ids=self", origin: Portal, headers: "dock-request");
        Assert.Equal(HttpStatusCode.NoContent, query.StatusCode);
        using var badgeQuery = await SendAsync(client, HttpMethod.Options, "/dock/badges?x=1", origin: Portal, headers: "dock-request");
        Assert.Equal(HttpStatusCode.Unauthorized, badgeQuery.StatusCode);
        using var missing = await SendAsync(client, HttpMethod.Options, "/else", origin: Portal, headers: "dock-request");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
    }

    [Fact]
    public async Task Gate_refusals_carry_cors_for_exact_paths_but_not_other_paths()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        using var status = await SendAsync(client, HttpMethod.Get, "/dock/status?ids=self", origin: Portal);
        Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
        Assert.Equal(Portal, status.Headers.GetValues("Access-Control-Allow-Origin").Single());
        using var badge = await SendAsync(client, HttpMethod.Get, "/dock/badges", origin: Portal);
        Assert.Equal(HttpStatusCode.Unauthorized, badge.StatusCode);
        Assert.Equal(Portal, badge.Headers.GetValues("Access-Control-Allow-Origin").Single());
        using var other = await SendAsync(client, HttpMethod.Get, "/else", origin: Portal);
        Assert.False(other.Headers.Contains("Access-Control-Allow-Origin"));
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Single().Mode = GateMode.LanOnly;
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var lan = await SendAsync(client, HttpMethod.Get, "/dock/status?ids=self", origin: Portal);
        Assert.Equal(HttpStatusCode.Forbidden, lan.StatusCode);
        Assert.Equal(Portal, lan.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task A_framed_guest_gets_a_host_only_prompt_and_gate_pages_only_allow_the_portal()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        using var frame = await SendAsync(client, HttpMethod.Get, "/plans?x=1", dest: "iframe");
        Assert.Equal(HttpStatusCode.Found, frame.StatusCode);
        var prompt = frame.Headers.Location!;
        Assert.Equal(Portal + GateDockSignin.Path, prompt.GetLeftPart(UriPartial.Path));
        Assert.Contains("homeport_gate_state", frame.Headers.GetValues("Set-Cookie").Single(), StringComparison.Ordinal);
        Assert.True(QueryHelpers.ParseQuery(prompt.Query).ContainsKey("state"));
        using var page = await SendAsync(client, HttpMethod.Get, prompt.PathAndQuery, host: "portal.example.test", dest: "iframe");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign in to HomePort", html, StringComparison.Ordinal);
        Assert.Contains("target=\"_blank\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.Ordinal);
        Assert.Contains("dockSignedIn=1", Uri.UnescapeDataString(Uri.UnescapeDataString(WebUtility.HtmlDecode(html))), StringComparison.Ordinal);
        Assert.Contains(GateHandshake.PortalPath, Uri.UnescapeDataString(WebUtility.HtmlDecode(html)), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'self'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Single().Maintenance = true;
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var maintenance = await SendAsync(client, HttpMethod.Get, "/plans", dest: "iframe");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, maintenance.StatusCode);
        var policy = maintenance.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains($"frame-ancestors {Portal};", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("'self'", policy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_top_level_sign_in_completes_the_app_host_handshake_before_returning_to_the_tab()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        using var frame = await SendAsync(client, HttpMethod.Get, "/plans?x=1", dest: "iframe");
        var state = frame.Headers.GetValues("Set-Cookie").Single(value => value.Contains("gate_state", StringComparison.Ordinal)).Split(';')[0];
        using var prompt = await SendAsync(client, HttpMethod.Get, frame.Headers.Location!.PathAndQuery, host: "portal.example.test");
        var html = WebUtility.HtmlDecode(await prompt.Content.ReadAsStringAsync(Ct));
        var href = System.Text.RegularExpressions.Regex.Match(html, "href=\"([^\"]+)\" target=\"_blank\"").Groups[1].Value;
        var handshake = QueryHelpers.ParseQuery(new Uri(Portal + href).Query)["rd"].ToString();
        var admin = await factory.AddUserAsync("dock-handshake", GroupLevels.Admin);
        using var signin = await SendAsync(client, HttpMethod.Get, $"/test/signin?user={admin.Id}", host: "portal.example.test");
        var session = signin.Headers.GetValues("Set-Cookie").Single(value => value.Contains(SessionCookie.SecureName, StringComparison.Ordinal)).Split(';')[0];
        using var issued = await SendAsync(client, HttpMethod.Get, handshake, host: "portal.example.test", cookie: session);
        Assert.Equal(HttpStatusCode.Found, issued.StatusCode);
        Assert.Equal("ship.example.test", issued.Headers.Location!.Host);
        using var redeemed = await SendAsync(client, HttpMethod.Get, issued.Headers.Location.PathAndQuery, cookie: state);
        Assert.Equal(HttpStatusCode.Found, redeemed.StatusCode);
        Assert.Equal("portal.example.test", redeemed.Headers.Location!.Host);
        Assert.Contains("dockSignedIn=1", redeemed.Headers.Location.Query, StringComparison.Ordinal);
        Assert.Contains(redeemed.Headers.GetValues("Set-Cookie"), value => value.Contains("__Host-homeport_gate=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_signed_in_persons_frame_goes_straight_through_the_handshake()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        var session = await SessionAsync(factory, client, "dock-frame", GroupLevels.Admin);
        using var frame = await SendAsync(client, HttpMethod.Get, "/plans?x=1", dest: "iframe");
        var state = StateOf(frame);
        using var issued = await PromptAsync(client, frame, session, "same-site");
        using var redeemed = await SendAsync(client, HttpMethod.Get, issued.Headers.Location!.PathAndQuery, dest: "iframe", cookie: state);

        Assert.Equal(HttpStatusCode.Found, issued.StatusCode);
        Assert.Equal(App + GateMiddleware.HandshakePath, issued.Headers.Location.GetLeftPart(UriPartial.Path));
        Assert.Equal("/plans?x=1", redeemed.Headers.Location?.OriginalString);
        Assert.Contains(redeemed.Headers.GetValues("Set-Cookie"), value => value.Contains("__Host-homeport_gate=", StringComparison.Ordinal));
    }

    /// <summary>Gated docking isn't for another port (protocol 13.7), and a frame from before that was said still signs in where the apps are.</summary>
    [Theory]
    [InlineData(null, App)]
    [InlineData(GateAppPort.Standard, App)]
    [InlineData(GateAppPort.HomePort, App + ":8443")]
    public async Task With_homeport_on_another_port_docking_says_what_to_change_and_the_frame_signs_in_where_the_apps_are(GateAppPort? port, string origin)
    {
        await using var factory = await FactoryAsync(portal: Portal + ":8443", port: port);
        using var client = factory.AnonymousClient();
        var session = await SessionAsync(factory, client, "dock-port", GroupLevels.Admin);
        using var frame = await SendAsync(client, HttpMethod.Get, "/plans?x=1", dest: "iframe");
        using var issued = await PromptAsync(client, frame, session, "same-site");

        Assert.Equal(Portal + ":8443" + GateDockSignin.Path, frame.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Equal(origin + GateMiddleware.HandshakePath, issued.Headers.Location!.GetLeftPart(UriPartial.Path));
        await using var scope = factory.Services.CreateAsyncScope();
        var info = await DockGate.ReadAsync(scope.ServiceProvider, new Uri(App), new Uri(Portal + ":8443"), Ct);
        Assert.StartsWith("Gated docking needs HomePort on the standard HTTPS port (443) for now. Its public address names port 8443", info.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cross-site", "iframe")]
    [InlineData(null, "iframe")]
    [InlineData("same-site", "document")]
    public async Task Another_sites_frame_or_a_window_never_starts_the_handshake_by_itself(string? site, string dest)
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        var session = await SessionAsync(factory, client, "dock-other", GroupLevels.Admin);
        using var frame = await SendAsync(client, HttpMethod.Get, "/", dest: "iframe");
        using var page = await PromptAsync(client, frame, session, site, dest);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Sign in to HomePort", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Empty(await factory.QueryAsync(db => db.GateHandshakeCodes.ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_browser_that_drops_the_apps_cookie_gets_an_explanation_instead_of_a_loop()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        var session = await SessionAsync(factory, client, "dock-loop", GroupLevels.Admin);
        var rounds = 0;
        string? html = null;
        while (html is null && rounds < 20)
        {
            using var frame = await SendAsync(client, HttpMethod.Get, "/", dest: "iframe");
            using var issued = await PromptAsync(client, frame, session, "same-site");
            if (issued.StatusCode == HttpStatusCode.OK)
            {
                html = await issued.Content.ReadAsStringAsync(Ct);
                break;
            }

            // Redeemed, but the next request comes back without the cookie it set.
            using var redeemed = await SendAsync(client, HttpMethod.Get, issued.Headers.Location!.PathAndQuery, dest: "iframe", cookie: StateOf(frame));
            Assert.Equal("/", redeemed.Headers.Location?.OriginalString);
            rounds++;
        }

        Assert.InRange(rounds, 1, GateSignInLoops.LoopAfter);
        Assert.Contains("Allow cookies for ship.example.test", html, StringComparison.Ordinal);
        // The new window says it's outside the tab, or the app could send it back there, to this page. Reload stays inside.
        Assert.Contains($"href=\"{App}/?dock_standalone=1\" target=\"_blank\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-reload=\"{App}/\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_prompt_uses_the_sign_in_pages_colours_and_the_visitors_theme()
    {
        await using var factory = await FactoryAsync();
        using var client = factory.AnonymousClient();
        using var frame = await SendAsync(client, HttpMethod.Get, "/", dest: "iframe");
        using var page = await PromptAsync(client, frame, "homeport_theme=dark", "same-site");
        var html = await page.Content.ReadAsStringAsync(Ct);

        Assert.Contains("href=\"/signin.css\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"ow-signin-page\" data-theme=\"dark\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_access_opens_homeport_in_the_whole_window_and_a_docked_frame_has_no_link()
    {
        await using var factory = await FactoryAsync(GroupLevels.Admin);
        using var client = factory.AnonymousClient();
        var session = await SessionAsync(factory, client, "dock-refused", GroupLevels.User);
        using var frame = await SendAsync(client, HttpMethod.Get, "/", dest: "iframe");
        using var issued = await PromptAsync(client, frame, session, "same-site");
        using var redeemed = await SendAsync(client, HttpMethod.Get, issued.Headers.Location!.PathAndQuery, dest: "iframe", cookie: StateOf(frame));
        var cookie = redeemed.Headers.GetValues("Set-Cookie").Single(value => value.Contains("__Host-homeport_gate=", StringComparison.Ordinal)).Split(';')[0];
        using var docked = await SendAsync(client, HttpMethod.Get, "/", dest: "iframe", cookie: cookie);
        using var window = await SendAsync(client, HttpMethod.Get, "/", dest: "document", cookie: cookie);

        Assert.Equal(HttpStatusCode.Forbidden, docked.StatusCode);
        Assert.DoesNotContain("<a ", await docked.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, window.StatusCode);
        Assert.Contains($"<a href=\"{Portal}/\" target=\"_top\">", await window.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static async Task<string> SessionAsync(HomePortFactory factory, HttpClient client, string name, int group)
    {
        var user = await factory.AddUserAsync(name, group);
        using var signin = await SendAsync(client, HttpMethod.Get, $"/test/signin?user={user.Id}", host: "portal.example.test");
        return signin.Headers.GetValues("Set-Cookie").Single(value => value.Contains(SessionCookie.SecureName, StringComparison.Ordinal)).Split(';')[0];
    }

    private static string StateOf(HttpResponseMessage frame) =>
        frame.Headers.GetValues("Set-Cookie").Single(value => value.Contains("gate_state", StringComparison.Ordinal)).Split(';')[0];

    private static async Task<HttpResponseMessage> PromptAsync(HttpClient client, HttpResponseMessage frame, string cookie, string? site, string dest = "iframe")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(frame.Headers.Location!.PathAndQuery, UriKind.Relative));
        request.Headers.Host = "portal.example.test";
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Accept", "text/html");
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Sec-Fetch-Dest", dest);
        request.Headers.Add("Sec-Fetch-Mode", "navigate");
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public void Credential_pages_exclude_self_unless_explicitly_configured()
    {
        Assert.EndsWith("frame-ancestors 'none'", SecurityHeaders.CredentialCsp([]), StringComparison.Ordinal);
        Assert.EndsWith("frame-ancestors https://other.example.test", SecurityHeaders.CredentialCsp(["https://other.example.test/"]), StringComparison.Ordinal);
        Assert.True(SecurityHeaders.IsCredentialPath("/signin"));
        Assert.True(SecurityHeaders.IsCredentialPath("/signin/reset"));
        Assert.True(SecurityHeaders.IsCredentialPath("/account/security"));
        Assert.True(SecurityHeaders.IsCredentialPath("/admin/users"));
        Assert.True(SecurityHeaders.IsCredentialPath("/admin/api-tokens"));
        Assert.True(SecurityHeaders.IsCredentialPath("/admin/signin"));
        Assert.True(SecurityHeaders.IsCredentialPath("/admin/oidc/entra"));
        Assert.True(SecurityHeaders.IsCredentialPath("/admin/backups"));
        Assert.False(SecurityHeaders.IsCredentialPath("/gate/dock-signin"));
        var status = SecurityHeaders.CredentialCsp([], ["https://ship.example.test"]);
        Assert.Contains("connect-src 'self' https://ship.example.test", status, StringComparison.Ordinal);
        Assert.EndsWith("frame-ancestors 'none'", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_app_that_says_nothing_about_framing_is_only_homeports_to_show_until_it_is_docked()
    {
        await using var backend = await GateBackend.StartAsync();
        await using var factory = await FactoryAsync();
        await factory.UpdateAsync(async db =>
        {
            var app = db.GatedApps.Single();
            (app.BackendUrl, app.AllowLocalBackend, app.Mode, app.Framing) = (backend.Url, true, GateMode.Open, GateFraming.AppOrHomePort);
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var client = factory.AnonymousClient();
        const string Path = "/page?h=ETag:%22v1%22";

        async Task<(string? Csp, string? Tag)> PageAsync()
        {
            using var page = await SendAsync(client, HttpMethod.Get, Path);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            return (page.Headers.TryGetValues("Content-Security-Policy", out var csp) ? string.Join(" | ", csp) : null, page.Headers.ETag?.Tag);
        }

        Task DockAsync(Action<DockApps> change) => factory.UpdateAsync(async db =>
        {
            await DockApps.UpdateAsync(db, new SettingsStore(db, TimeProvider.System), apps =>
            {
                change(apps);
                return Task.FromResult(true);
            }, Ct);
        });

        // Docked through the gate: exactly what the app sent (Dock 13.7).
        Assert.Equal((null, "\"v1\""), await PageAsync());

        // The pairing doesn't count any more, then it's gone.
        await DockAsync(apps => apps.Apps.Values.Single().GatedChanged = true);
        var (changed, tag) = await PageAsync();
        Assert.Equal($"frame-ancestors 'self' {Portal}", changed);
        Assert.StartsWith("\"v1-hpf", tag, StringComparison.Ordinal);
        await DockAsync(apps => apps.Apps.Clear());
        Assert.Equal($"frame-ancestors 'self' {Portal}", (await PageAsync()).Csp);
    }

    private static async Task<HomePortFactory> FactoryAsync(int minGroup = GroupLevels.User, string portal = Portal, GateAppPort? port = null)
    {
        var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", portal)] };
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, AppPort = port }, Ct);
            await store.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            var app = new GatedApp { Host = "ship.example.test", BackendUrl = "http://127.0.0.1:9", HostOnlyCookie = true, MinGroupId = minGroup };
            db.GatedApps.Add(app);
            var tab = new Tab { Name = "Rigging", Url = App + "/", Image = "dashboard-icons::ship", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var json = FakeDockApp.DefaultManifest.Replace("\"pairing\"", "\"status\": {\"path\":\"/dock/status\"}, \"badges\": {\"path\":\"/dock/badges\"}, \"pairing\"", StringComparison.Ordinal)
                .Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal);
            await store.SaveAsync(DockApps.Section, new DockApps
            {
                Apps = new() { [tab.Id] = new DockApp { Origin = App, Gated = true, Grants = "status badge", Manifest = json } },
            }, Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        return factory;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string host = "ship.example.test",
        string? origin = null, string? headers = null, string? dest = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (headers is not null)
        {
            request.Headers.Add("Access-Control-Request-Method", "GET");
            request.Headers.Add("Access-Control-Request-Headers", headers);
        }
        if (dest is not null)
        {
            request.Headers.Add("Sec-Fetch-Dest", dest);
            request.Headers.Add("Accept", "text/html");
        }
        return await client.SendAsync(request, Ct);
    }
}
