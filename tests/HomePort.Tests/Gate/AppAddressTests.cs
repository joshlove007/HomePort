using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Gate;

/// <summary>
/// A stand-in app for the address test: fixed answers per path (status, type, body, Location), 404 for anything else;
/// a page whose body starts with <c>COOKIE:name=value</c> sets that cookie and answers the rest.
/// </summary>
public sealed class PageBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Dictionary<string, (int Status, string Type, string Body, string? Location)> _pages;

    private PageBackend(WebApplication app, Dictionary<string, (int, string, string, string?)> pages)
    {
        _app = app;
        _pages = pages;
    }

    public Uri Url => new(_app.Urls.First().TrimEnd('/') + "/");

    public static async Task<PageBackend> StartAsync(Dictionary<string, (int, string, string, string?)> pages)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var backend = new PageBackend(app, pages);
        app.Run(async context =>
        {
            if (!backend._pages.TryGetValue(context.Request.Path.Value ?? "/", out var page))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.StatusCode = page.Status;
            context.Response.ContentType = page.Type;
            if (page.Location is not null)
            {
                context.Response.Headers.Location = page.Location;
            }

            var body = page.Body;
            if (body.StartsWith("COOKIE:", StringComparison.Ordinal))
            {
                var end = body.IndexOf('\n', StringComparison.Ordinal);
                context.Response.Headers.SetCookie = body[7..end];
                body = body[(end + 1)..];
            }

            await context.Response.WriteAsync(body);
        });
        await app.StartAsync();
        return backend;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// HomePort with the gate on at <c>https://portal.example.com</c> and path-mode apps on its own host: <c>/kept</c> (the
/// prefix reaches the app), <c>/stripped</c> (it doesn't), <c>/unconfirmed</c> (nobody trusted it yet), <c>/admin</c>
/// (one of HomePort's own paths, put in the database by hand) and <c>/down</c> (nothing listens). All are open apps.
/// </summary>
public sealed class PathAppFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.AddRange(
                App("/kept", Backend.Url, confirmed: true, strip: false, bar: true),
                App("/stripped", Backend.Url, confirmed: true, strip: true, bar: false),
                App("/unconfirmed", Backend.Url, confirmed: false, strip: false, bar: false),
                App("/admin", Backend.Url, confirmed: true, strip: false, bar: false),
                App("/down", "http://127.0.0.1:9/", confirmed: true, strip: false, bar: false));
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    private static GatedApp App(string prefix, string backend, bool confirmed, bool strip, bool bar) => new()
    {
        Host = "portal.example.com", PathPrefix = prefix, BackendUrl = backend, AllowLocalBackend = true, Mode = GateMode.Paths,
        PathPrefixes = ["/never"], SameOriginConfirmed = confirmed, StripPathPrefix = strip, InjectBar = bar,
    };

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class PathAppTests(PathAppFixture fixture) : IClassFixture<PathAppFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/kept/hello", "/kept/hello")]
    [InlineData("/KEPT/hello?x=1", "/KEPT/hello")]
    [InlineData("/kept/", "/kept/")]
    [InlineData("/stripped/hello", "/hello")]
    [InlineData("/stripped/", "/")]
    public async Task A_path_app_gets_its_requests_with_the_prefix_kept_or_stripped(string path, string seen)
    {
        using var response = await GetAsync(path);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(seen, json.RootElement.GetProperty("path").GetString());
        // HomePort's own headers never go on an app's answer: it keeps its own policy (none here).
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        Assert.False(response.Headers.Contains("X-Frame-Options"));
    }

    [Theory]
    [InlineData("/stripped/r?h=Location:/login&status=302", "/stripped/login")]
    [InlineData("/kept/r?h=Location:/kept/next&status=302", "/kept/next")]
    [InlineData("/kept/r?h=Location:/login&status=302", "/kept/login")]
    [InlineData("/kept/r?h=Location:https://elsewhere.example.net/x&status=302", "https://elsewhere.example.net/x")]
    public async Task Redirects_stay_under_the_prefix(string path, string location)
    {
        using var response = await GetAsync(path);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(location, response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("/stripped/c?h=Set-Cookie:a=1;%20Path=/", "a=1; Path=/stripped")]
    [InlineData("/stripped/c?h=Set-Cookie:a=1;%20Path=/web", "a=1; Path=/stripped/web")]
    [InlineData("/kept/c?h=Set-Cookie:a=1;%20Path=/", "a=1; Path=/kept")]
    [InlineData("/kept/c?h=Set-Cookie:a=1;%20Path=/kept/web", "a=1; Path=/kept/web")]
    [InlineData("/kept/c?h=Set-Cookie:a=1", "a=1; Path=/kept")]
    [InlineData("/kept/?x=1&h=Set-Cookie:a=1;%20HttpOnly", "a=1; HttpOnly; Path=/kept")]
    [InlineData("/stripped/?h=Set-Cookie:a=1", "a=1; Path=/stripped")]
    [InlineData("/kept/c?h=Set-Cookie:__Secure-a=1;%20Path=/;%20Secure", "__Secure-a=1; Path=/kept; Secure")]
    [InlineData("/kept/c?h=Set-Cookie:a=1;%20path%20=%20/", "a=1; Path=/kept")]
    public async Task Cookies_stay_under_the_prefix(string path, string cookie)
    {
        using var response = await GetAsync(path);

        Assert.Equal(cookie, Assert.Single(response.Headers.GetValues("Set-Cookie")));
    }

    [Fact]
    public async Task A_path_app_cannot_set_a_host_cookie_for_all_of_homeport_and_the_drop_is_logged_once_by_name()
    {
        using var first = await GetAsync("/kept/c?h=Set-Cookie:__Host-session=s3cr3t-value;%20Path=/;%20Secure&h=Set-Cookie:kept=1");
        using var second = await GetAsync("/kept/c?h=Set-Cookie:__host-other=s3cr3t-value;%20Path=/;%20Secure");

        Assert.Equal("kept=1; Path=/kept", Assert.Single(first.Headers.GetValues("Set-Cookie")));
        Assert.False(second.Headers.Contains("Set-Cookie"));
        var warnings = fixture.Factory.Logs.Entries.Where(entry => entry.Message.Contains("__Host- cookie", StringComparison.Ordinal)).ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("__Host-session", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/kept/admin")]
    [InlineData("/kept/signin")]
    [InlineData("/kept/app.css")]
    [InlineData("/kept/_framework/blazor.web.js")]
    [InlineData("/kept/api/bar/apps?path=/kept")]
    public async Task HomePorts_own_pages_are_never_served_under_an_app_prefix(string path)
    {
        using var response = await GetAsync(path);
        var body = await response.Content.ReadAsStringAsync(Cancel);

        Assert.StartsWith("{\"method\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HomePorts_service_worker_handles_only_its_own_paths_so_path_apps_are_never_its()
    {
        using var response = await GetAsync("/sw.js");
        var script = await response.Content.ReadAsStringAsync(Cancel);

        // An allow-list of HomePort's own first segments, and no list of apps that could go stale in a running worker.
        var own = Assert.Single(script.Split('\n'), line => line.StartsWith("const OWN = ", StringComparison.Ordinal));
        var segments = System.Text.Json.JsonSerializer.Deserialize<string[]>(own["const OWN = ".Length..].TrimEnd(';', '\r'))!;
        Assert.Contains("admin", segments);
        Assert.Contains("tab", segments);
        Assert.DoesNotContain("apps", segments);
        Assert.DoesNotContain("kept", segments);
        Assert.DoesNotContain("stripped", segments);
        Assert.DoesNotContain("down", segments);
        Assert.DoesNotContain("/kept", script, StringComparison.Ordinal);
        Assert.DoesNotContain("APPS", script, StringComparison.Ordinal);
        Assert.Contains("url.origin !== self.location.origin || !ours(url.pathname) || bypassed(url.pathname)", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_app_that_isnt_reachable_gets_the_gates_plain_page_not_homeports()
    {
        using var response = await GetAsync("/down/", dest: "document");
        var body = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("App unavailable", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hp-portal", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/unconfirmed/hello")]
    [InlineData("/admin")]
    public async Task Unconfirmed_apps_and_homeports_own_paths_are_never_proxied(string path)
    {
        using var response = await GetAsync(path);
        var body = await response.Content.ReadAsStringAsync(Cancel);

        Assert.DoesNotContain("\"method\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Factory.Services.GetRequiredService<GateConfig>().Routes, route => route.PathPrefix is "/unconfirmed" or "/admin");
    }

    [Fact]
    public async Task A_path_apps_bar_lives_under_its_prefix_and_reads_the_list_same_origin_only()
    {
        using var page = await GetAsync("/kept/page?type=text/html", dest: "document");
        using var script = await GetAsync("/kept/.homeport/bar.js", dest: "script");
        using var sameOrigin = await GetAsync("/api/bar/apps?path=/kept", headers: [("Sec-Fetch-Site", "same-origin")]);
        using var crossSite = await GetAsync("/api/bar/apps?path=/kept", headers: [("Sec-Fetch-Site", "cross-site"), ("Origin", "https://evil.example.net")]);
        using var otherApp = await GetAsync("/api/bar/apps?path=/stripped", headers: [("Sec-Fetch-Site", "same-origin")]);

        Assert.Contains("/kept/.homeport/bar.js?v=", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Contains("\"apps\":\"https://portal.example.com/api/bar/apps?path=%2Fkept\"", await script.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Contains("\"name\":\"Kept\"", await script.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, sameOrigin.StatusCode);
        Assert.False(sameOrigin.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
        Assert.False(crossSite.Headers.Contains("Access-Control-Allow-Origin"));
        // The bar is off for /stripped.
        Assert.Equal(HttpStatusCode.Forbidden, otherApp.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? dest = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        if (dest is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", dest);
            request.Headers.Accept.ParseAdd("text/html");
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await fixture.Client.SendAsync(request, Cancel);
        await response.Content.LoadIntoBufferAsync(Cancel);
        return response;
    }
}

/// <summary>Slugs, reserved paths, header rewrites, the wildcard probe and the address test, without a gate in between.</summary>
public sealed class AppAddressUnitTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AppAddressUnitTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Jellyfin", "jellyfin")]
    [InlineData("Home Assistant", "home-assistant")]
    [InlineData("  Café  Ünïcode!! ", "cafe-unicode")]
    [InlineData("***", "app")]
    [InlineData("", "app")]
    public void A_tab_name_makes_a_slug(string name, string slug) => Assert.Equal(slug, AppSlugs.For(name));

    [Fact]
    public void HomePorts_own_first_segments_are_reserved()
    {
        var reserved = AppSlugs.Reserved(_factory.Services);

        foreach (var segment in new[] { "admin", "api", "account", "signin", "signout", "tab", "_framework", ".homeport", "bar", "apps", "healthz", "app.css", "js", "css", "icons" })
        {
            Assert.Contains(segment, reserved);
        }

        Assert.DoesNotContain("jellyfin", reserved);
    }

    [Theory]
    [InlineData("/jellyfin", true)]
    [InlineData("/home-assistant", true)]
    [InlineData("/apps/admin", true)]
    [InlineData("/admin", false)]
    [InlineData("/api", false)]
    [InlineData("/apps", false)]
    [InlineData("/Jellyfin", false)]
    [InlineData("/a/b", false)]
    [InlineData("/jellyfin/", false)]
    public void Only_slugs_off_homeports_own_paths_are_served(string prefix, bool usable) =>
        Assert.Equal(usable, GateConfig.IsUsablePrefix(prefix, AppSlugs.Reserved(_factory.Services)));

    [Theory]
    [InlineData("a=1", false, "a=1; Path=/app")]
    [InlineData("a=1; HttpOnly", true, "a=1; HttpOnly; Path=/app")]
    [InlineData("a=1; Path=/", true, "a=1; Path=/app")]
    [InlineData("a=1; Path=/web/", true, "a=1; Path=/app/web")]
    [InlineData("a=1; Path=/", false, "a=1; Path=/app")]
    [InlineData("a=1; Path=/app/x", false, "a=1; Path=/app/x")]
    [InlineData("a=1; Path=relative", false, "a=1; Path=/app")]
    [InlineData("__Secure-a=1; Path=/; Secure", false, "__Secure-a=1; Path=/app; Secure")]
    [InlineData("__Host-a=1; Path=/; Secure", false, null)]
    [InlineData("__HOST-a=1; Secure", true, null)]
    public void A_cookie_path_ends_up_under_the_prefix_or_the_cookie_is_dropped(string field, bool strip, string? expected) =>
        Assert.Equal(expected, GatePathPrefix.CookiePath(field, "/app", strip));

    [Theory]
    [InlineData("a=1; Path=/base/web", true, "a=1; Path=/app/web")]
    [InlineData("a=1; Path=/base", true, "a=1; Path=/app")]
    [InlineData("a=1; Path=/base/", true, "a=1; Path=/app")]
    [InlineData("a=1; Path=/elsewhere", true, "a=1; Path=/app")]
    [InlineData("a=1; Path=/base/app/x", false, "a=1; Path=/app/x")]
    [InlineData("a=1; Path=/basement", false, "a=1; Path=/app")]
    public void A_cookie_path_loses_the_backends_base_path_like_a_redirect(string field, bool strip, string expected) =>
        Assert.Equal(expected, GatePathPrefix.CookiePath(field, "/app", strip, "/base"));

    [Theory]
    [InlineData("next", true, "/app//dir/next")]
    [InlineData("../up", false, "/app//up")]
    public void Relative_redirects_keep_doubled_slashes_as_browsers_do(string location, bool strip, string expected) =>
        Assert.Equal(expected, GatePathPrefix.Location(location, "/app", strip, "https://portal.example.com", new Uri("http://192.168.1.10:8096/"), "/app//dir/page"));

    [Theory]
    [InlineData("/login", true, "/app/login")]
    [InlineData("/", true, "/app/")]
    [InlineData("/app/next", false, "/app/next")]
    [InlineData("/apple", false, "/app/apple")]
    [InlineData("/login", false, "/app/login")]
    [InlineData("http://192.168.1.10:8096/web/", true, "https://portal.example.com/app/web/")]
    [InlineData("https://portal.example.com/app/x", false, "https://portal.example.com/app/x")]
    [InlineData("https://other.example.net/x", true, "https://other.example.net/x")]
    [InlineData("next", true, "/app/web/next")]
    [InlineData("?page=2", false, "/app/web/page?page=2")]
    [InlineData("../login", true, "/app/login")]
    [InlineData("../../login", false, "/app/login")]
    [InlineData("/web/../../login", true, "/app/login")]
    [InlineData("/app/web/../../login", false, "/app/login")]
    [InlineData("/web/%2e%2e/%2E%2E/login", true, "/app/login")]
    [InlineData("\\login", true, "/app/login")]
    [InlineData("mailto:admin@example.net", true, "mailto:admin@example.net")]
    [InlineData("https:\t//portal.example.com/admin", true, "https://portal.example.com/app/admin")]
    [InlineData("http://192.168.1.10:8096\t/web/", true, "https://portal.example.com/app/web/")]
    [InlineData(" /lo\ngin", true, "/app/login")]
    [InlineData("//", true, "/app/")]
    [InlineData("//evil.example.net/", true, "//evil.example.net/")]
    [InlineData("//portal.example.com/login", true, "https://portal.example.com/app/login")]
    [InlineData("/\\portal.example.com/login", false, "https://portal.example.com/app/login")]
    [InlineData("//192.168.1.10:8096/web/", true, "https://portal.example.com/app/web/")]
    [InlineData("/login?next=\\x#\\y", true, "/app/login?next=\\x#\\y")]
    [InlineData("\\a\\b?next=\\x", true, "/app/a/b?next=\\x")]
    [InlineData("//portal.example.com\\a\\b?x=\\y", false, "https://portal.example.com/app/a/b?x=\\y")]
    [InlineData("http://192.168.1.10:8096/web/?q=a\\b", true, "https://portal.example.com/app/web/?q=a\\b")]
    [InlineData("next?q=a\\b", true, "/app/web/next?q=a\\b")]
    [InlineData("#top", true, "/app/web/page#top")]
    public void Locations_are_mapped_under_the_prefix(string location, bool strip, string expected) =>
        Assert.Equal(expected, GatePathPrefix.Location(location, "/app", strip, "https://portal.example.com", new Uri("http://192.168.1.10:8096/"), "/app/web/page"));

    [Theory]
    [InlineData("http://upstream/base/login", true, "https://portal.example.com/app/login")]
    [InlineData("http://upstream/base", true, "https://portal.example.com/app/")]
    [InlineData("http://upstream/base/app/login", false, "https://portal.example.com/app/login")]
    [InlineData("/base/login?x=1", true, "/app/login?x=1")]
    [InlineData("/login", true, "/app/login")]
    [InlineData("http://upstream/elsewhere", true, "http://upstream/elsewhere")]
    [InlineData("//upstream/base/login", true, "https://portal.example.com/app/login")]
    [InlineData("//upstream:80/base/login", true, "https://portal.example.com/app/login")]
    [InlineData("../login", true, "/app/login")]
    [InlineData("../../../login", true, "/app/login")]
    public void Redirects_lose_the_backends_base_path_before_getting_the_prefix(string location, bool strip, string expected) =>
        Assert.Equal(expected, GatePathPrefix.Location(location, "/app", strip, "https://portal.example.com", new Uri("http://upstream/base/"), "/app/web/page"));

    [Fact]
    public async Task The_wildcard_probe_knows_its_own_answer()
    {
        var probes = _factory.Services.GetRequiredService<WildcardProbes>();
        using var client = new HttpClient(_factory.Server.CreateHandler());

        var (works, detail) = await new WildcardProbe(client, probes).TestAsync("portal.example.com", new Uri("https://portal.example.com"), Cancel);

        Assert.True(works, detail);
        Assert.StartsWith("Works:", detail, StringComparison.Ordinal);
    }

    public static TheoryData<Exception, string> ProbeFailures => new()
    {
        { new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound)), "doesn't resolve" },
        { new HttpRequestException("tls", new AuthenticationException("bad certificate")), "certificate" },
        { new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)), "connection failed" },
        { new TaskCanceledException("timeout"), "Nothing answered" },
    };

    [Theory]
    [MemberData(nameof(ProbeFailures))]
    public async Task The_wildcard_probe_says_what_is_missing(Exception failure, string words)
    {
        using var client = new HttpClient(new FailingHandler(failure));

        var (works, detail) = await new WildcardProbe(client, new WildcardProbes(TimeProvider.System)).TestAsync("example.com", new Uri("https://portal.example.com"), Cancel);

        Assert.False(works);
        Assert.Contains(words, detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_name_with_a_rule_of_its_own_is_used_by_something_else()
    {
        // The real HomePort, but the probe under way is another one's: like a name the reverse proxy sends elsewhere.
        using var client = new HttpClient(_factory.Server.CreateHandler());

        var (works, detail) = await new WildcardProbe(client, new WildcardProbes(TimeProvider.System)).TestHostAsync("jellyfin.example.com", new Uri("https://portal.example.com"), Cancel);

        Assert.False(works);
        Assert.Equal("jellyfin.example.com is already used by something else on your network (a reverse proxy rule or DNS record of its own), so it doesn't reach HomePort.", detail);
    }

    [Fact]
    public async Task Another_server_answering_is_not_a_working_wildcard()
    {
        // The real HomePort, but the probe under way is another one's: it answers 404, as anything else would.
        using var client = new HttpClient(_factory.Server.CreateHandler());

        var (works, detail) = await new WildcardProbe(client, new WildcardProbes(TimeProvider.System)).TestAsync("example.com", new Uri("https://portal.example.com"), Cancel);

        Assert.False(works);
        Assert.Contains("but not this HomePort", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_test_says_works_or_what_breaks()
    {
        await using var backend = await PageBackend.StartAsync(new()
        {
            ["/good/"] = (200, "text/html", "<html><head><title>Good</title><script src=\"/good/main.js\"></script><link href=\"style.css\" rel=\"stylesheet\"></head></html>", null),
            ["/good/main.js"] = (200, "text/javascript", "1", null),
            ["/"] = (200, "text/html", "<html><head><title>Jellyfin</title><script src=\"/web/main.js\"></script><link href=\"/web/a.css\"></head></html>", null),
            ["/broken/"] = (200, "text/html", "<script src=\"/broken/missing.js\"></script>", null),
            ["/away/"] = (302, "text/plain", "", "https://elsewhere.example.net/"),
            ["/x/"] = (200, "text/html", "<base href=\"/x\"><script src=\"main.js\"></script>", null),
            ["/base/"] = (200, "text/html", "<base href=\"/\"><a href=\"x\">x</a>", null),
            ["/cdn/"] = (200, "text/html", "<base href=\"https://cdn.example.net/assets/\"><a href=\"x\">x</a>", null),
            ["/plain/"] = (200, "text/html", "<base href=\"http://portal.example.com/plain/\"><a href=\"x\">x</a>", null),
            ["/hostcookie/"] = (200, "text/html", "COOKIE:__Host-sid=1; Path=/; Secure\n<html><a href=\"x\">x</a></html>", null),
            ["/relative/"] = (302, "text/plain", "", "login"),
            ["/relative/login"] = (200, "text/html", "<html><title>Sign in</title></html>", null),
        });
        // Like HomePort's own client for it: redirects are the test's to follow, through the gate's rewrite.
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var test = new AppAddressTest(client);
        const string portal = "https://portal.example.com";

        var good = await test.RunAsync(At(backend, "/good"), portal, "Good", Cancel);
        var rootLinks = await test.RunAsync(At(backend, "/jellyfin", strip: true), portal, "Media", Cancel);
        var missing = await test.RunAsync(At(backend, "/nothing"), portal, "Sonarr", Cancel);
        var broken = await test.RunAsync(At(backend, "/broken"), portal, "App", Cancel);
        var away = await test.RunAsync(At(backend, "/away"), portal, "App", Cancel);
        var baseTag = await test.RunAsync(At(backend, "/base"), portal, "App", Cancel);
        var cdn = await test.RunAsync(At(backend, "/cdn"), portal, "App", Cancel);
        Assert.True(cdn.Works, cdn.Summary);
        // "main.js" resolves to /main.js, even when the prefix is the folder's only letter.
        Assert.False((await test.RunAsync(At(backend, "/x"), portal, "App", Cancel)).Works);
        var plain = await test.RunAsync(At(backend, "/plain"), portal, "App", Cancel);
        Assert.Contains(plain.Problems, problem => problem.Contains("go to http://portal.example.com instead of https://portal.example.com", StringComparison.Ordinal));
        var hostCookie = await test.RunAsync(At(backend, "/hostcookie"), portal, "Jellyfin", Cancel);
        var relative = await test.RunAsync(At(backend, "/relative"), portal, "App", Cancel);

        Assert.True(relative.Works, relative.Summary);
        Assert.True(good.Works, good.Summary);
        Assert.Equal("Works", good.Summary);
        Assert.False(rootLinks.Works);
        Assert.Contains("It links to /web/ at the site root, outside /jellyfin/.", rootLinks.Problems);
        Assert.StartsWith("Jellyfin: set Dashboard > Networking > Base URL to /jellyfin", rootLinks.Hint, StringComparison.Ordinal);
        Assert.Contains("Sonarr answers HTTP 404 at /nothing/.", missing.Problems);
        Assert.StartsWith("Sonarr: set Settings > General > URL Base to /nothing", missing.Hint, StringComparison.Ordinal);
        Assert.Contains("/broken/missing.js answers HTTP 404.", broken.Problems);
        Assert.Contains(away.Problems, problem => problem.Contains("redirects to", StringComparison.Ordinal) && problem.Contains("outside /away/", StringComparison.Ordinal));
        Assert.Contains(baseTag.Problems, problem => problem.Contains("<base href=\"/\">", StringComparison.Ordinal));
        Assert.Equal(["This app uses __Host- cookies, which can't work under a path; use a subdomain."], hostCookie.Problems);
        Assert.Contains("subdomain", hostCookie.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_address_test_follows_cookies_and_the_apps_host_setting()
    {
        var hosts = new List<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var backend = builder.Build();
        backend.Run(context =>
        {
            hosts.Add(context.Request.Host.Value!);
            // Signs a first visit in with a cookie and a redirect, as many apps do.
            if (context.Request.Cookies.ContainsKey("sid"))
            {
                context.Response.ContentType = "text/html";
                return context.Response.WriteAsync("<base href=\"/app\"><a href=\"x\">x</a>");
            }

            context.Response.Headers.SetCookie = "sid=1; Path=/";
            context.Response.Redirect("/app/");
            return Task.CompletedTask;
        });
        await backend.StartAsync(Cancel);
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        var app = new GatedApp { Host = "portal.example.com", PathPrefix = "/app", BackendUrl = backend.Urls.First() + "/", PreserveHost = false };

        var report = await new AppAddressTest(client).RunAsync(app, "https://portal.example.com", "App", Cancel);

        // Only the base tag is wrong: without its slash, "x" resolves to /x.
        Assert.Equal(["Its pages set <base href=\"/app\">, so their links point outside /app/."], report.Problems);
        Assert.All(hosts, host => Assert.StartsWith("127.0.0.1:", host, StringComparison.Ordinal));

        // A cookie the gate wouldn't pass on isn't sent here either.
        app.ForwardCookies = GateCookieForwarding.OnlyNamed;
        var withheld = await new AppAddressTest(client).RunAsync(app, "https://portal.example.com", "App", Cancel);

        Assert.Equal(["App answers HTTP 302 at /app/."], withheld.Problems);
    }

    private static GatedApp At(PageBackend backend, string prefix, bool strip = false) =>
        new() { Host = "portal.example.com", PathPrefix = prefix, StripPathPrefix = strip, BackendUrl = backend.Url.AbsoluteUri };

    [Theory]
    [InlineData("qBittorrent", "Strip the prefix")]
    [InlineData("Portainer", "Strip the prefix")]
    [InlineData("Home Assistant", "can't run under a path")]
    [InlineData("Vaultwarden", "DOMAIN")]
    [InlineData("Radarr", "URL Base to /x")]
    [InlineData("Something", "base URL")]
    public void Well_known_apps_get_their_own_hint(string name, string words) =>
        Assert.Contains(words, AppAddressTest.Hint(name, "/x"), StringComparison.Ordinal);

    private sealed class FailingHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromException<HttpResponseMessage>(failure);
    }
}

/// <summary>
/// HomePort at <c>https://portal.example.com</c>, for the app address tests. Its probe of an app's address reaches this
/// same test server, as a working wildcard would, except for the names in <see cref="Elsewhere"/>, which another server
/// answers (a reverse proxy rule of their own).
/// </summary>
public sealed class PortalFactoryFixture : IAsyncDisposable
{
    public PortalFactoryFixture() =>
        Factory = new()
        {
            Settings = [("HomePort:PublicUrl", "https://portal.example.com")],
            // The stand-in answers at once; a busy machine mustn't turn that into "nothing answered".
            TestServices = services => services.AddHttpClient<WildcardProbe>(client => client.Timeout = TimeSpan.FromMinutes(5))
                .ConfigurePrimaryHttpMessageHandler(() => new ProbeHandler(this)),
        };

    public HomePortFactory Factory { get; }

    public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Elsewhere { get; } = new(StringComparer.Ordinal);

    public ValueTask DisposeAsync() => Factory.DisposeAsync();

    private sealed class ProbeHandler(PortalFactoryFixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fixture.Elsewhere.ContainsKey(request.RequestUri!.Host))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("nginx") };
            }

            using var server = new HttpMessageInvoker(fixture.Factory.Server.CreateHandler());
            var response = await server.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            return response;
        }
    }
}

/// <summary>The tab editor's one click: apps made, changed and removed with their tabs (<see cref="AppAddresses"/>).</summary>
public sealed class AppAddressSyncTests(PortalFactoryFixture fixture) : IClassFixture<PortalFactoryFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Fact]
    public async Task A_this_window_tab_gets_a_path_app_once_trusted_and_loses_it_when_it_opens_otherwise()
    {
        var (admin, tab) = await SetUpAsync("Path Media " + Suffix(), gateOn: true, lan: false, wildcard: null);
        var request = new AppAddressRequest();

        var refused = await SyncAsync(admin, tab.Id, request);
        Assert.Contains("would share HomePort's address", refused.Error?.Message, StringComparison.Ordinal);
        Assert.Null(await AppForAsync(tab.Id));

        request.ConfirmTrust = true;
        var created = await SyncAsync(admin, tab.Id, request);
        var slug = AppSlugs.For(tab.Name);
        var app = await AppForAsync(tab.Id);
        Assert.Null(created.Error);
        Assert.Equal("Created", created.Outcome?.Action);
        Assert.True(app is { Host: "portal.example.com", Mode: GateMode.Gate, InjectBar: true, SameOriginConfirmed: true, BackendUrl: "http://192.168.1.50:8096/" });
        Assert.Equal("/" + slug, app!.PathPrefix);
        Assert.Equal(GroupLevels.User, app.MinGroupId);
        Assert.Equal($"https://portal.example.com/{slug}/", (await TabAsync(tab.Id)).Url);
        var audit = await AuditAsync();
        Assert.Contains(audit, entry => entry.Action == "gate.app.create" && entry.Detail?.Contains(tab.Name, StringComparison.Ordinal) == true);
        Assert.Contains(audit, entry => entry.Action == "gate.app.trust");

        // The group follows the tab's; the address stays.
        await UpdateTabAsync(tab.Id, t => t.GroupId = GroupLevels.CoAdmin);
        var updated = await SyncAsync(admin, tab.Id, new AppAddressRequest());
        Assert.Equal("Updated", updated.Outcome?.Action);
        Assert.Equal(GroupLevels.CoAdmin, (await AppForAsync(tab.Id))!.MinGroupId);
        Assert.Contains(await AuditAsync(), entry => entry.Action == "gate.app.update" && entry.Detail?.Contains("MinGroupId", StringComparison.Ordinal) == true);

        // Opening it inside HomePort instead removes the app, and the tab gets the app's own address back.
        await UpdateTabAsync(tab.Id, t => t.Type = TabType.Iframe);
        var removed = await SyncAsync(admin, tab.Id, new AppAddressRequest());
        Assert.Equal("Removed", removed.Outcome?.Action);
        Assert.Null(await AppForAsync(tab.Id));
        Assert.Equal("http://192.168.1.50:8096/", (await TabAsync(tab.Id)).Url);
        Assert.Contains(await AuditAsync(), entry => entry.Action == "gate.app.delete" && entry.Detail?.Contains(tab.Name, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_working_wildcard_gives_a_subdomain_and_a_taken_one_gets_a_number()
    {
        var name = "Sub Media " + Suffix();
        var slug = AppSlugs.For(name);
        var (admin, tab) = await SetUpAsync(name, gateOn: true, lan: false, wildcard: true);
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = $"{slug}.apps.example.com", BackendUrl = "http://192.168.1.60/" });
            await db.SaveChangesAsync(Cancel);
        });

        var created = await SyncAsync(admin, tab.Id, new AppAddressRequest());

        Assert.Null(created.Error);
        var app = await AppForAsync(tab.Id);
        Assert.Equal($"{slug}-2.apps.example.com", app!.Host);
        Assert.Null(app.PathPrefix);
        // HomePort's session cookie stays on its own host, so the handshake signs people in on the subdomain.
        Assert.True(app.HostOnlyCookie);
        Assert.Equal($"https://{slug}-2.apps.example.com/", (await TabAsync(tab.Id)).Url);
        Assert.Contains(created.Outcome!.Notes, note => note.Contains("already an app on the gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_window_tab_gets_the_subdomain_it_names_with_the_bar_it_chose_and_can_move_or_give_it_back()
    {
        var (admin, tab) = await SetUpAsync("Window Media " + Suffix(), gateOn: true, lan: false, wildcard: true);
        await UpdateTabAsync(tab.Id, t => t.SameWindow = false);
        var name = "media-" + Suffix();

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Outcome);
        Assert.Null(await AppForAsync(tab.Id));

        var created = await SyncAsync(admin, tab.Id, new AppAddressRequest { OwnAddress = true, Name = name, Bar = GateBarChoice.TopBar, BarMakesRoom = false });
        Assert.Null(created.Error);
        Assert.Equal("Created", created.Outcome?.Action);
        Assert.True(await AppForAsync(tab.Id) is { InjectBar: true, BarStyle: GateBarStyle.TopBar, BarOverlapsPage: true, PathPrefix: null } app && app.Host == $"{name}.apps.example.com");
        Assert.Equal($"https://{name}.apps.example.com/", (await TabAsync(tab.Id)).Url);

        // Another name moves it; the backend and the tab's group stay.
        var moved = await SyncAsync(admin, tab.Id, new AppAddressRequest { OwnAddress = true, Name = name + "-tv", Bar = GateBarChoice.Pill });
        Assert.Null(moved.Error);
        Assert.Contains(moved.Outcome!.Notes, note => note.Contains($"moved from {name}.apps.example.com", StringComparison.Ordinal));
        Assert.True(await AppForAsync(tab.Id) is { BarStyle: GateBarStyle.Pill, BackendUrl: "http://192.168.1.50:8096/" } again && again.Host == $"{name}-tv.apps.example.com");
        Assert.Equal($"https://{name}-tv.apps.example.com/", (await TabAsync(tab.Id)).Url);

        // Giving it back removes the app and the tab opens where the app runs, as before.
        var removed = await SyncAsync(admin, tab.Id, new AppAddressRequest { OwnAddress = false });
        Assert.Equal("Removed", removed.Outcome?.Action);
        Assert.Null(await AppForAsync(tab.Id));
        Assert.Equal("http://192.168.1.50:8096/", (await TabAsync(tab.Id)).Url);
    }

    [Fact]
    public async Task The_app_may_sign_people_in_itself_and_a_mode_set_on_the_gate_page_is_left_alone()
    {
        var (admin, tab) = await SetUpAsync("Self Sign " + Suffix(), gateOn: true, lan: false, wildcard: true);
        var signsIn = new AppAddressRequest { AppSignsIn = true };

        // The editor asks before a new app starts public.
        Assert.True(AppAddresses.MakesPublic(await PlanAsync(await TabAsync(tab.Id), signsIn), signsIn));
        Assert.Null((await SyncAsync(admin, tab.Id, signsIn)).Error);
        Assert.Equal(GateMode.Open, (await AppForAsync(tab.Id))!.Mode);
        var appId = (await AppForAsync(tab.Id))!.Id;
        // Saved as made public, for the security alert; asking again for what it already is changes nothing.
        Assert.False(AppAddresses.MakesPublic(await PlanAsync(await TabAsync(tab.Id), signsIn), signsIn));
        Task<int> MadePublicAsync() => ReadAsync(db => db.AuditLog.CountAsync(a => a.Action == GateAdmin.PublicAction && a.Detail!.StartsWith($"Gated app {appId} '"), Cancel));
        Assert.Equal(1, await MadePublicAsync());

        var back = await SyncAsync(admin, tab.Id, new AppAddressRequest { AppSignsIn = false });
        Assert.Equal("Updated", back.Outcome?.Action);
        Assert.Equal(GateMode.Gate, (await AppForAsync(tab.Id))!.Mode);
        Assert.True(AppAddresses.MakesPublic(await PlanAsync(await TabAsync(tab.Id), signsIn), signsIn));

        // LAN skips sign-in, chosen on Admin > Gate: the tab editor doesn't offer the choice, and doesn't change it.
        await Factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a => a.SetProperty(x => x.Mode, GateMode.Lan), Cancel));
        Assert.False(AppAddresses.MakesPublic(await PlanAsync(await TabAsync(tab.Id), signsIn), signsIn));
        Assert.Null((await SyncAsync(admin, tab.Id, signsIn)).Error);
        Assert.Equal(GateMode.Lan, (await AppForAsync(tab.Id))!.Mode);

        // Opening an app to everyone takes an Admin.
        await Factory.UpdateAsync(db => db.GatedApps.Where(a => a.Id == appId).ExecuteUpdateAsync(a => a.SetProperty(x => x.Mode, GateMode.Gate), Cancel));
        var coAdmin = await Factory.AddUserAsync("co-open-" + Suffix(), GroupLevels.CoAdmin);
        var refused = await SyncAsync(new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, null), tab.Id, signsIn);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Error?.Status);
        Assert.Equal(GateMode.Gate, (await AppForAsync(tab.Id))!.Mode);

        // Switched to it again by an Admin: another entry.
        Assert.Null((await SyncAsync(admin, tab.Id, signsIn)).Error);
        Assert.Equal(2, await MadePublicAsync());
    }

    [Fact]
    public async Task The_bar_names_the_app_after_its_own_tab_even_with_another_tab_on_the_same_address()
    {
        var (admin, tab) = await SetUpAsync("Own Tab " + Suffix(), gateOn: true, lan: false, wildcard: true);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        var address = (await TabAsync(tab.Id)).Url!;
        // A shortcut listed first, on the same address: "current" too, but not the app's own tab.
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Aaa shortcut " + Suffix(), Url = address + "web/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = -1 });
            await db.SaveChangesAsync(Cancel);
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var user = await Factory.AddUserAsync("here-" + Suffix(), GroupLevels.User);
        using var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.OverHttps(SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
        var host = new Uri(address).Host;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{BarApps.Path}?host={host}", UriKind.Relative));
        request.Headers.Host = "portal.example.com";
        request.Headers.TryAddWithoutValidation("Origin", $"https://{host}");
        request.Headers.TryAddWithoutValidation("Cookie", session);

        using var response = await client.SendAsync(request, Cancel);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(tab.Name, json.RootElement.GetProperty("here").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_name_taken_on_the_gate_or_used_elsewhere_on_the_network_is_refused_with_a_free_one()
    {
        var name = "busy-x" + Suffix();
        var (admin, tab) = await SetUpAsync("Busy " + Suffix(), gateOn: true, lan: false, wildcard: true);
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = $"{name}.apps.example.com", BackendUrl = "http://192.168.1.61/" });
            await db.SaveChangesAsync(Cancel);
        });

        var taken = await PlanAsync(await TabAsync(tab.Id), new AppAddressRequest { Name = name });
        Assert.Equal($"{name}.apps.example.com is already an app on the gate. Try {name}-2.apps.example.com.", taken.Problem);
        Assert.Equal(name + "-2", taken.Alternative);
        Assert.Contains("lower-case letters", (await PlanAsync(await TabAsync(tab.Id), new AppAddressRequest { Name = "Not a name!" })).Problem, StringComparison.Ordinal);

        // The gate can't see the reverse proxy's own rules, so the name itself is asked before it's taken.
        fixture.Elsewhere[$"{name}-2.apps.example.com"] = true;
        var elsewhere = await SyncAsync(admin, tab.Id, new AppAddressRequest { Name = name + "-2" });
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, elsewhere.Error?.Status);
        Assert.Equal($"{name}-2.apps.example.com is already used by something else on your network (a reverse proxy rule or DNS record of its own), " +
                     $"so it doesn't reach HomePort. Try {name}-3.apps.example.com, or another name.", elsewhere.Error?.Message);
        Assert.Null(await AppForAsync(tab.Id));

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest { Name = name + "-3" })).Error);
        Assert.Equal($"{name}-3.apps.example.com", (await AppForAsync(tab.Id))!.Host);
    }

    [Fact]
    public async Task A_local_backend_is_offered_in_the_editor_and_allowed_from_there()
    {
        var (admin, tab) = await SetUpAsync("Local " + Suffix(), gateOn: true, lan: false, wildcard: true, url: "http://127.0.0.1:8096/");

        var plan = await PlanAsync(await TabAsync(tab.Id), new AppAddressRequest());
        Assert.True(plan is { NeedsBackend: true, NeedsLocalBackend: true });
        Assert.Contains("Allow a local backend", plan.Problem, StringComparison.Ordinal);

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest { AllowLocalBackend = true })).Error);
        Assert.True(await AppForAsync(tab.Id) is { AllowLocalBackend: true, BackendUrl: "http://127.0.0.1:8096/" });
    }

    [Fact]
    public async Task Without_working_subdomains_a_new_window_tab_keeps_its_address_and_says_why()
    {
        var (admin, tab) = await SetUpAsync("No Wildcard " + Suffix(), gateOn: true, lan: false, wildcard: false);
        await UpdateTabAsync(tab.Id, t => t.SameWindow = false);

        var refused = await SyncAsync(admin, tab.Id, new AppAddressRequest { OwnAddress = true });

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused.Error?.Status);
        Assert.Equal("It can't have an address of its own yet, so this tab keeps opening the address above. test", refused.Error?.Message);
        Assert.Null(await AppForAsync(tab.Id));
        Assert.Equal("http://192.168.1.50:8096/", (await TabAsync(tab.Id)).Url);
    }

    [Fact]
    public async Task The_message_names_the_step_that_is_missing()
    {
        var (admin, tab) = await SetUpAsync("Missing Step " + Suffix(), gateOn: true, lan: false, wildcard: false);

        var notChosen = await SyncAsync(admin, tab.Id, new AppAddressRequest());
        var notTicked = await SyncAsync(admin, tab.Id, new AppAddressRequest { UsePath = true });

        Assert.Contains("Choose \"Use HomePort's address instead\"", notChosen.Error?.Message, StringComparison.Ordinal);
        Assert.StartsWith($"Tick the box that says you trust {tab.Name}", notTicked.Error?.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Choose", notTicked.Error?.Message, StringComparison.Ordinal);
        Assert.Null(await AppForAsync(tab.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("jelly")]
    [InlineData("https://")]
    public async Task An_address_still_being_typed_is_no_problem_with_the_backend(string typed)
    {
        await SetUpAsync("Still Typing " + Suffix(), gateOn: true, lan: false, wildcard: false);
        var draft = new Tab { Name = "Still typing", Url = typed, Type = TabType.NewWindow, SameWindow = true };

        var plan = await PlanAsync(draft, new AppAddressRequest());
        var wrong = await PlanAsync(draft, new AppAddressRequest { Backend = "ftp://192.168.1.50" });

        Assert.True(plan is { NeedsAddress: true, NeedsBackend: false });
        Assert.StartsWith("Fill in the app's address first", plan.Problem, StringComparison.Ordinal);
        Assert.True(wrong is { NeedsAddress: false, NeedsBackend: true });
        Assert.Contains("http(s)", wrong.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_path_app_moves_to_a_subdomain_once_they_work()
    {
        var (admin, tab) = await SetUpAsync("Path Later " + Suffix(), gateOn: true, lan: false, wildcard: false);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest { ConfirmTrust = true })).Error);
        Assert.NotNull((await AppForAsync(tab.Id))!.PathPrefix);
        await SetUpAsync("unused " + Suffix(), gateOn: true, lan: false, wildcard: true);
        var name = "later-" + Suffix();

        var moved = await SyncAsync(admin, tab.Id, new AppAddressRequest { Name = name });

        Assert.Null(moved.Error);
        Assert.True(await AppForAsync(tab.Id) is { PathPrefix: null, HostOnlyCookie: true } app && app.Host == $"{name}.apps.example.com");
        Assert.Equal($"https://{name}.apps.example.com/", (await TabAsync(tab.Id)).Url);
    }

    [Fact]
    public async Task A_name_on_homeports_own_paths_goes_under_apps_and_a_taken_path_gets_a_number()
    {
        var (admin, first) = await SetUpAsync("Admin", gateOn: true, lan: false, wildcard: false);
        var plan = await PlanAsync(first, new AppAddressRequest());
        Assert.Equal("/apps/admin", plan.Prefix);
        Assert.Contains(plan.Notes, note => note.Contains("one of HomePort's own addresses", StringComparison.Ordinal));

        Assert.Null((await SyncAsync(admin, first.Id, new AppAddressRequest { ConfirmTrust = true })).Error);
        var second = await AddTabAsync("Admin!", GroupLevels.User);
        var again = await PlanAsync(second, new AppAddressRequest());
        Assert.Equal("/apps/admin-2", again.Prefix);
    }

    [Fact]
    public async Task The_gate_must_be_on_and_the_editor_may_turn_it_on_when_it_has_lan_networks()
    {
        var (admin, tab) = await SetUpAsync("Gate Off " + Suffix(), gateOn: false, lan: false, wildcard: true);
        var noLan = await SyncAsync(admin, tab.Id, new AppAddressRequest { TurnOnGate = true });
        Assert.Contains("no home network set", noLan.Error?.Message, StringComparison.Ordinal);

        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.LanNetworks = ["192.168.1.0/24"];
            await settings.SaveAsync(GateSettings.Section, gate);
        });
        var notAsked = await SyncAsync(admin, tab.Id, new AppAddressRequest());
        Assert.Contains("Let HomePort answer for its apps", notAsked.Error?.Message, StringComparison.Ordinal);

        var turnedOn = await SyncAsync(admin, tab.Id, new AppAddressRequest { TurnOnGate = true });
        Assert.Null(turnedOn.Error);
        Assert.True((await ReadAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section))).ProxyEnabled);
        Assert.Contains(await AuditAsync(), entry => entry.Action == "gate.proxy" && entry.Detail?.Contains("tab editor", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task An_existing_app_saves_with_the_gate_off_and_the_editor_may_still_turn_it_on()
    {
        var (admin, tab) = await SetUpAsync("Gate Off Later " + Suffix(), gateOn: true, lan: true, wildcard: true);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = false;
            await settings.SaveAsync(GateSettings.Section, gate);
        });

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        Assert.False((await ReadAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section))).ProxyEnabled);

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest { TurnOnGate = true })).Error);
        Assert.True((await ReadAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<GateSettings>(GateSettings.Section))).ProxyEnabled);
    }

    [Fact]
    public async Task Only_admins_make_app_addresses_and_a_co_admin_cant_undo_one()
    {
        var (admin, tab) = await SetUpAsync("Co Admin " + Suffix(), gateOn: true, lan: false, wildcard: true);
        var coAdmin = await Factory.AddUserAsync("co-" + Suffix(), GroupLevels.CoAdmin);
        var asCoAdmin = new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, null);

        var nothing = await SyncAsync(asCoAdmin, tab.Id, new AppAddressRequest());
        Assert.Null(nothing.Error);
        Assert.Null(nothing.Outcome);
        Assert.Null(await AppForAsync(tab.Id));

        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        await UpdateTabAsync(tab.Id, t => t.SameWindow = false);
        var refused = await SyncAsync(asCoAdmin, tab.Id, new AppAddressRequest());
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Error?.Status);
    }

    [Fact]
    public async Task The_backend_comes_from_the_local_address_too_and_never_from_a_page_or_the_apps_own_host()
    {
        // Only the local address set: it's the one the portal opens, so it's where the app runs.
        var (admin, local) = await SetUpAsync("Local Only " + Suffix(), gateOn: true, lan: false, wildcard: true, url: "");
        await UpdateTabAsync(local.Id, t => (t.Url, t.LocalUrl) = (null, "http://192.168.1.51:8096/"));
        var localPlan = await PlanAsync(await TabAsync(local.Id), new AppAddressRequest());
        Assert.Null(localPlan.Problem);
        Assert.Equal("http://192.168.1.51:8096/", localPlan.Backend);

        // A page in the app isn't a proxy base: the admin says where it runs, and the tab opens the app's start page.
        var page = await AddTabAsync("Entry Page " + Suffix(), GroupLevels.User, "http://192.168.1.50:8096/web/index.html");
        Assert.Contains("a page in the app", (await PlanAsync(page, new AppAddressRequest())).Problem, StringComparison.Ordinal);
        Assert.Contains("http://192.168.1.50:8096/", (await PlanAsync(page, new AppAddressRequest())).Problem, StringComparison.Ordinal);
        Assert.Null((await SyncAsync(admin, page.Id, new AppAddressRequest { Backend = "http://192.168.1.50:8096" })).Error);
        Assert.Equal("http://192.168.1.50:8096/", (await AppForAsync(page.Id))!.BackendUrl);

        // The gate never proxies an app's address to itself, new or existing.
        var name = "Loop " + Suffix();
        var loop = await AddTabAsync(name, GroupLevels.User, $"http://{AppSlugs.For(name)}.apps.example.com:8096/");
        var refused = await SyncAsync(admin, loop.Id, new AppAddressRequest());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused.Error?.Status);
        Assert.Contains("the address the app gets on the gate", refused.Error?.Message, StringComparison.Ordinal);
        Assert.Null(await AppForAsync(loop.Id));
        var pageHost = (await AppForAsync(page.Id))!.Host;
        var moved = await SyncAsync(admin, page.Id, new AppAddressRequest { Backend = $"http://{pageHost}:8096/" });
        Assert.Contains("the address the app gets on the gate", moved.Error?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_co_admin_cant_move_a_managed_tab_by_flipping_how_it_opens()
    {
        var (admin, tab) = await SetUpAsync("Flip " + Suffix(), gateOn: true, lan: false, wildcard: true);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        var address = (await TabAsync(tab.Id)).Url;
        var coAdmin = await Factory.AddUserAsync("flip-" + Suffix(), GroupLevels.CoAdmin);
        var asCoAdmin = new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, null);

        // In the editor: "New window" unlocks the address, which gets changed, then "This window" again, and Save.
        var edited = await TabAsync(tab.Id);
        edited.SameWindow = false;
        edited.Url = "https://elsewhere.example.net/";
        edited.SameWindow = true;
        AdminError? error = null;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await AdminWrite.RunAsync(db, async () =>
            {
                // As the Tabs page saves it: the edit onto the stored row, then the app address, in one transaction.
                var stored = await db.Tabs.SingleAsync(t => t.Id == tab.Id, Cancel);
                HomePort.Web.Tabs.TabRules.ApplyEdit(db, stored, edited);
                await db.SaveChangesAsync(Cancel);
                error = (await AppAddresses.SyncAsync(db, scope.ServiceProvider, asCoAdmin, TimeProvider.System, stored, new AppAddressRequest(), Confirmed.Done)).Error;
                return error;
            }, Cancel);
        }

        Assert.Equal(StatusCodes.Status403Forbidden, error?.Status);
        Assert.Equal(address, (await TabAsync(tab.Id)).Url);
        Assert.NotNull(await AppForAsync(tab.Id));
    }

    [Fact]
    public async Task The_compat_api_keeps_a_tabs_app_address_in_step_and_only_admins_change_it()
    {
        var (admin, tab) = await SetUpAsync("Api Tab " + Suffix(), gateOn: true, lan: false, wildcard: true);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest())).Error);
        using var coAdmin = await Factory.SignedInClientAsync(await Factory.AddUserAsync("api-co-" + Suffix(), GroupLevels.CoAdmin));
        using var asAdmin = await Confirmed.ClientAsync(Factory, (await ReadAsync(db => db.Users.SingleAsync(u => u.Id == admin.Id!.Value, Cancel)))!);

        // A co-admin may neither delete it nor change how it opens or who sees it.
        using (var refused = await coAdmin.DeleteAsync(new Uri($"/api/v2/tabs/{tab.Id}", UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(coAdmin, tab.Id, new { group_id = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(coAdmin, tab.Id, new { type = 1 })).StatusCode);
        Assert.Equal(GroupLevels.User, (await TabAsync(tab.Id)).GroupId);
        Assert.NotNull(await AppForAsync(tab.Id));

        // An Admin changing the group changes the app's; changing how it opens removes the app.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(asAdmin, tab.Id, new { group_id = 2 })).StatusCode);
        Assert.Equal(2, (await AppForAsync(tab.Id))!.MinGroupId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutAsync(asAdmin, tab.Id, new { url = "https://elsewhere.example.net/" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(asAdmin, tab.Id, new { type = 1 })).StatusCode);
        Assert.Null(await AppForAsync(tab.Id));
        Assert.Equal("http://192.168.1.50:8096/", (await TabAsync(tab.Id)).Url);

        // Deleting a tab with an app address removes the app and takes it off the running gate.
        var (_, other) = await SetUpAsync("Api Delete " + Suffix(), gateOn: true, lan: false, wildcard: true);
        Assert.Null((await SyncAsync(admin, other.Id, new AppAddressRequest())).Error);
        var otherHost = (await AppForAsync(other.Id))!.Host;
        var gate = Factory.Services.GetRequiredService<GateConfig>();
        await gate.ReloadAsync(Cancel);
        Assert.Contains(gate.Routes, route => route.Host == otherHost);
        using (var deleted = await asAdmin.DeleteAsync(new Uri($"/api/v2/tabs/{other.Id}", UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        Assert.Null(await AppForAsync(other.Id));
        Assert.False(await ReadAsync(db => db.Tabs.AnyAsync(t => t.Id == other.Id, Cancel)));
        Assert.DoesNotContain(gate.Routes, route => route.Host == otherHost);
        Assert.Contains(await AuditAsync(), entry => entry.Action == "gate.app.delete" && entry.Detail?.Contains("removed with its tab", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task An_import_never_takes_a_path_app_or_homeports_own_host()
    {
        var (admin, tab) = await SetUpAsync("Import Path " + Suffix(), gateOn: true, lan: false, wildcard: false);
        Assert.Null((await SyncAsync(admin, tab.Id, new AppAddressRequest { ConfirmTrust = true })).Error);
        var before = (await AppForAsync(tab.Id))!;
        const string file = """{ "format": "homeport-gate/1", "apps": [ { "host": "portal.example.com", "upstream": "http://192.168.1.99:80", "mode": "lan" } ] }""";

        (GateImportPlan? Plan, AdminError? Error) result = default;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var options = scope.ServiceProvider.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>();
            await AdminWrite.RunAsync(db, async () =>
            {
                result = await GateImport.ImportAsync(db, admin, TimeProvider.System, options, file, Confirmed.Done);
                return result.Error;
            }, Cancel);
        }

        Assert.NotNull(result.Error);
        Assert.Contains(result.Plan!.Errors, error => error.Contains("HomePort's own host", StringComparison.Ordinal));
        var after = (await AppForAsync(tab.Id))!;
        Assert.Equal((before.BackendUrl, before.Mode, before.PathPrefix), (after.BackendUrl, after.Mode, after.PathPrefix));
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, int tabId, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/tabs/{tabId}", UriKind.Relative)) { Content = System.Net.Http.Json.JsonContent.Create(body) };
        var response = await client.SendAsync(request, Cancel);
        await response.Content.LoadIntoBufferAsync(Cancel);
        return response;
    }

    [Fact]
    public async Task A_tab_on_a_gated_app_added_by_hand_keeps_it()
    {
        var host = "manual-" + Suffix() + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = host, BackendUrl = "http://192.168.1.70/", InjectBar = true });
            await db.SaveChangesAsync(Cancel);
        });
        var (admin, tab) = await SetUpAsync("Manual " + Suffix(), gateOn: true, lan: false, wildcard: true, url: $"https://{host}/");

        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var offer = await AppAddresses.PlanAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider, tab,
                new AppAddressRequest { OwnAddress = true }, Cancel);
            Assert.Equal(host, offer.Manual?.Host);
        }
        var outcome = await SyncAsync(admin, tab.Id, new AppAddressRequest());

        Assert.Equal("Uses", outcome.Outcome?.Action);
        Assert.Null(await AppForAsync(tab.Id));
        Assert.Equal($"https://{host}/", (await TabAsync(tab.Id)).Url);
    }

    [Fact]
    public async Task Subdomains_need_homeport_on_the_default_port_for_the_sign_in_handshake()
    {
        await using var odd = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com:8443")] };
        await odd.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.Wildcard = new WildcardCheck("portal.example.com", true, DateTime.UtcNow, "test");
            await settings.SaveAsync(GateSettings.Section, gate);
        });
        var tab = new Tab { Name = "Odd Port", Url = "http://192.168.1.50:8096/", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User };
        AppAddressPlan plan;
        await using (var scope = odd.Services.CreateAsyncScope())
        {
            plan = await AppAddresses.PlanAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider, tab, new AppAddressRequest { OwnAddress = true }, Cancel);
        }

        Assert.Null(plan.Host);
        Assert.Contains("uses port 8443", plan.Problem, StringComparison.Ordinal);
        Assert.Contains("default port (443)", plan.Problem, StringComparison.Ordinal);

        // A full-page tab still gets HomePort's own address, which needs no handshake.
        tab.SameWindow = true;
        await using (var scope = odd.Services.CreateAsyncScope())
        {
            plan = await AppAddresses.PlanAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider, tab, new AppAddressRequest(), Cancel);
        }

        Assert.Equal("/odd-port", plan.Prefix);
        Assert.False(plan.Subdomains);
        Assert.StartsWith("HomePort's address uses port 8443", plan.NoSubdomains, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_public_url_or_an_app_domain_of_its_own_it_says_what_to_do()
    {
        await using var bare = new HomePortFactory();
        var tab = new Tab { Name = "Bare", Url = "http://192.168.1.50:8096/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User };
        AppAddressPlan plan;
        await using (var scope = bare.Services.CreateAsyncScope())
        {
            plan = await AppAddresses.PlanAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider, tab, new AppAddressRequest(), Cancel);
        }

        Assert.Contains("HomePort__PublicUrl", plan.Problem, StringComparison.Ordinal);

        // With a public URL and no app domain set, the app domain is HomePort's own host.
        Assert.Equal("portal.example.com", WildcardProbe.AppDomain(new GateSettings(), "https://portal.example.com"));
        Assert.Equal("apps.example.com", WildcardProbe.AppDomain(new GateSettings { AppDomain = "Apps.Example.com." }, "https://portal.example.com"));
    }

    private static string Suffix() => Guid.NewGuid().ToString("N")[..6];

    private async Task<(CurrentUser Admin, Tab Tab)> SetUpAsync(string name, bool gateOn, bool lan, bool? wildcard, string url = "http://192.168.1.50:8096/")
    {
        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = gateOn;
            gate.LanNetworks = lan ? ["192.168.1.0/24"] : [];
            gate.AppDomain = "apps.example.com";
            gate.Wildcard = wildcard is { } works ? new WildcardCheck("apps.example.com", works, DateTime.UtcNow, "test") : null;
            await settings.SaveAsync(GateSettings.Section, gate);
        });
        var user = await Factory.AddUserAsync("addr-" + Suffix(), GroupLevels.Admin);
        return (new CurrentUser(user.Id, user.Username, GroupLevels.Admin, null), await AddTabAsync(name, GroupLevels.User, url));
    }

    private async Task<Tab> AddTabAsync(string name, int group, string url = "http://192.168.1.50:8096/")
    {
        var tab = new Tab { Name = name, Url = url, Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = group };
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
        });
        return tab;
    }

    private async Task<(AppAddressOutcome? Outcome, AdminError? Error)> SyncAsync(CurrentUser caller, int tabId, AppAddressRequest request)
    {
        // Like the Tabs page: inside one admin transaction, committed only without an error.
        (AppAddressOutcome?, AdminError?) result = (null, null);
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        await AdminWrite.RunAsync(db, async () =>
        {
            var tab = await db.Tabs.SingleAsync(t => t.Id == tabId, Cancel);
            result = await AppAddresses.SyncAsync(db, scope.ServiceProvider, caller, TimeProvider.System, tab, request, Confirmed.Done);
            return result.Item2;
        }, Cancel);
        return result;
    }

    private async Task<AppAddressPlan> PlanAsync(Tab tab, AppAddressRequest request)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await AppAddresses.PlanAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider, tab, request, Cancel);
    }

    private Task UpdateTabAsync(int id, Action<Tab> change) => Factory.UpdateAsync(async db =>
    {
        change(await db.Tabs.SingleAsync(t => t.Id == id, Cancel));
        await db.SaveChangesAsync(Cancel);
    });

    private Task<GatedApp?> AppForAsync(int tabId) => ReadAsync(db => db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.TabId == tabId, Cancel));

    private Task<Tab> TabAsync(int id) => ReadAsync(db => db.Tabs.AsNoTracking().SingleAsync(t => t.Id == id, Cancel));

    private Task<List<AuditEntry>> AuditAsync() => ReadAsync(db => db.AuditLog.AsNoTracking().OrderBy(a => a.Id).ToListAsync(Cancel));

    private async Task<T> ReadAsync<T>(Func<HomePortDb, Task<T>> read)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}
