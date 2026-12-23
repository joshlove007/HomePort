using System.Net;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.WebUtilities;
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

    private static async Task<HomePortFactory> FactoryAsync()
    {
        var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Portal)] };
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            await store.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            var app = new GatedApp { Host = "ship.example.test", BackendUrl = "http://127.0.0.1:9", HostOnlyCookie = true };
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
