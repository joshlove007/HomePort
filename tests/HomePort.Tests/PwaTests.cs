using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Pwa;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class PwaTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_service_worker_is_served_fresh_as_javascript_with_its_version()
    {
        await SetEnabledAsync(true);
        using var client = factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/sw.js", UriKind.Relative), Cancel);
        var script = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Contains($"const VERSION = '{PwaEndpoints.Version}';", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__HOMEPORT_SW_VERSION__", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__HOMEPORT_SW_OWN__", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_service_worker_allows_homeports_own_paths_and_never_the_ones_path_apps_live_under()
    {
        var own = PwaEndpoints.OwnSegments(factory.Services).ToList();

        Assert.Contains("admin", own);
        Assert.Contains("pwa", own);
        Assert.Contains("css", own);
        // Path-mode apps go under /apps/<slug> when their own name is HomePort's, and elsewhere only off this list.
        Assert.DoesNotContain(own, segment => segment.Equals("apps", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("const OWN = [\"admin\",\"b\"];", PwaEndpoints.WorkerFor(["b", "Admin"]), StringComparison.Ordinal);
    }

    [Fact]
    public void The_service_worker_never_touches_the_api_sign_in_the_gate_or_blazor_and_only_stores_immutable_files()
    {
        var script = PwaEndpoints.Worker;

        var bypass = Assert.Single(script.Split('\n'), line => line.StartsWith("const BYPASS", StringComparison.Ordinal));
        Assert.Equal(
            "const BYPASS = ['/api', '/auth', '/.homeport', '/gate', '/_blazor', '/_framework', '/signin', '/signout', '/sso'];",
            bypass.Trim());
        // Whole segments of the decoded, lower-case path, so /API/x, /%61pi/x and /api?x are bypassed too.
        Assert.Contains("path = decodeURIComponent(pathname).toLowerCase();", script, StringComparison.Ordinal);
        Assert.Contains("return BYPASS.some((root) => path === root || path.startsWith(root + '/'));", script, StringComparison.Ordinal);
        Assert.Contains("url.origin !== self.location.origin || !ours(url.pathname) || bypassed(url.pathname)", script, StringComparison.Ordinal);

        // Requests it might answer: GET only, never with credentials in an Authorization header, same origin only.
        Assert.Contains("request.method !== 'GET' || request.headers.has('Authorization')", script, StringComparison.Ordinal);
        Assert.Contains("url.origin !== self.location.origin", script, StringComparison.Ordinal);
        // Pages are never stored, only answered with the offline page when the network fails, and never in a tab's iframe.
        Assert.Contains("request.destination === 'document'", script, StringComparison.Ordinal);
        Assert.Contains("event.respondWith(fetch(request).catch(() => offline()))", script, StringComparison.Ordinal);
        // The only writes: the offline page, its theme script and its font at install, and fingerprinted, immutable,
        // public files.
        Assert.Equal(2, CountOf(script, "cache.put(") + CountOf(script, "cache.add(") + CountOf(script, "cache.addAll("));
        Assert.Contains("cache.addAll([OFFLINE_URL, OFFLINE_THEME_URL, OFFLINE_FONT_URL].map(", script, StringComparison.Ordinal);
        Assert.Contains("cacheControl.includes('immutable')", script, StringComparison.Ordinal);
        Assert.Contains("!/no-store|private|no-cache/.test(cacheControl)", script, StringComparison.Ordinal);
        Assert.Contains("!/cookie|authorization|\\*/.test(vary)", script, StringComparison.Ordinal);
        Assert.Contains("response.headers.has('Set-Cookie')", script, StringComparison.Ordinal);
        Assert.Contains("url.search === '' && FINGERPRINTED.test(url.pathname)", script, StringComparison.Ordinal);
        // Files for a same-origin page in a tab's iframe, or for a requester it can't identify, bypass the cache.
        Assert.Contains("const client = event.clientId ? await self.clients.get(event.clientId) : null;", script, StringComparison.Ordinal);
        Assert.Contains("if (!client || client.frameType !== 'top-level') {\n    return fetch(request);", script, StringComparison.Ordinal);
        // What's stored is fetched without cookies and keyed by address only.
        Assert.Contains("fetch(new Request(request.url, { credentials: 'omit', redirect: 'error' }))", script, StringComparison.Ordinal);
        Assert.Contains("cache.put(request.url, response.clone())", script, StringComparison.Ordinal);
        Assert.DoesNotContain("cache.put(request,", script, StringComparison.Ordinal);
        // A new version replaces the old cache.
        Assert.Contains("key.startsWith(PREFIX) && key !== CACHE", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_load_the_worker_script_and_link_the_manifest_while_the_app_is_on()
    {
        await SetEnabledAsync(true);
        using var client = factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);

        Assert.Contains("<link rel=\"manifest\"", html, StringComparison.Ordinal);
        Assert.Matches("<script src=\"js/pwa\\.[a-z0-9]+\\.js\" data-pwa=\"on\"", html);
    }

    [Fact]
    public async Task Turning_the_app_off_drops_the_manifest_and_serves_a_worker_that_removes_itself()
    {
        await SetEnabledAsync(false);
        try
        {
            using var client = factory.AnonymousClient();

            var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);
            var worker = await client.GetStringAsync(new Uri("/sw.js", UriKind.Relative), Cancel);

            Assert.DoesNotContain("rel=\"manifest\"", html, StringComparison.Ordinal);
            Assert.Contains("data-pwa=\"off\"", html, StringComparison.Ordinal);
            Assert.Contains("self.registration.unregister()", worker, StringComparison.Ordinal);
            Assert.DoesNotContain("'fetch'", worker, StringComparison.Ordinal);
        }
        finally
        {
            await SetEnabledAsync(true);
        }
    }

    [Fact]
    public async Task The_offline_page_needs_nothing_but_its_theme_script_and_font_which_the_worker_keeps()
    {
        using var client = factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri(PwaEndpoints.OfflinePath, UriKind.Relative), Cancel);
        var html = await response.Content.ReadAsStringAsync(Cancel);
        using var theme = await client.GetAsync(new Uri("/pwa/offline-theme.js", UriKind.Relative), Cancel);
        using var font = await client.GetAsync(new Uri("/_content/OwnWaters.UI/fonts/InterVariable.woff2", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("You're offline", html, StringComparison.Ordinal);
        // One script (CSP is script-src 'self'), and nothing else it loads but Inter.
        Assert.Equal(1, CountOf(html, "<script"));
        Assert.Contains("<script src=\"/pwa/offline-theme.js\"></script>", html, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(html, " src="));
        Assert.Contains("src: url(\"/_content/OwnWaters.UI/fonts/InterVariable.woff2\") format(\"woff2\");", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, theme.StatusCode);
        Assert.Contains("homeport_theme=(light|dark)", await theme.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, font.StatusCode);
        // With the network gone the worker answers both from the cache the page is in.
        Assert.Contains("const OFFLINE_FONT_URL = '/_content/OwnWaters.UI/fonts/InterVariable.woff2';", PwaEndpoints.Worker, StringComparison.Ordinal);
        Assert.Contains("(url.pathname === OFFLINE_THEME_URL || url.pathname === OFFLINE_FONT_URL) && url.search === ''", PwaEndpoints.Worker, StringComparison.Ordinal);
        Assert.Contains("caches.match(url.pathname, { cacheName: CACHE })", PwaEndpoints.Worker, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_admins_switch_the_app_and_the_switch_is_audited()
    {
        var admin = await factory.AddUserAsync("pwa-admin", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("pwa-coadmin", GroupLevels.CoAdmin);
        try
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;

            var refused = await PwaSettings.SaveAsync(services, new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, null), TimeProvider.System, false);
            var saved = await PwaSettings.SaveAsync(services, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null), TimeProvider.System, false);

            Assert.Equal(StatusCodes.Status403Forbidden, refused?.Status);
            Assert.Null(saved);
            Assert.False((await PwaSettings.ReadAsync(services.GetRequiredService<SettingsStore>(), Cancel)).Enabled);
            var entry = await services.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking().SingleAsync(a => a.UserId == admin.Id, Cancel);
            Assert.Equal("config.update", entry.Action);
            Assert.Equal("Installable app: enabled (on -> off)", entry.Detail);
        }
        finally
        {
            await SetEnabledAsync(true);
        }
    }

    private Task SetEnabledAsync(bool enabled) =>
        factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PwaSettings.Section, new PwaSettings { Enabled = enabled }, Cancel));

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
}
