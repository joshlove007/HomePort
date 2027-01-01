using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Dock;

/// <summary>
/// A small Dock app for tests, in memory: it serves a manifest and an icon, frames its embed page for the hosts it's
/// paired with (the same CSP <c>frame-ancestors</c> whether or not the request says <c>Sec-Fetch-Dest: iframe</c>,
/// protocol §10.4), and has a pairing page that approves with a 303 to <c>return_uri</c>. Its page loads
/// <c>fake-dock-app.js</c>, which speaks the protocol in a browser (and in the script tests).
/// </summary>
public sealed class FakeDockApp : IAsyncDisposable
{
    public const string Origin = "https://ship.example.test";

    private readonly WebApplication _app;


    /// <summary>In memory, or on <paramref name="listenUrl"/> (a LAN address over http) to try it in a browser.</summary>
    public FakeDockApp(string? listenUrl = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        if (listenUrl is null)
        {
            builder.WebHost.UseTestServer();
        }
        else
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            Requests.Enqueue(new FakeDockRequest(context.Request.Method, context.Request.Path + context.Request.QueryString,
                context.Request.Headers.Cookie.ToString(), context.Request.Headers.Authorization.ToString(), context.Request.Headers["Sec-Fetch-Dest"].ToString())
            {
                Host = context.Request.Headers.Host.ToString(),
                ForwardedHost = context.Request.Headers["X-Forwarded-Host"].ToString(),
                ForwardedProto = context.Request.Headers["X-Forwarded-Proto"].ToString(),
                ForwardedFor = context.Request.Headers["X-Forwarded-For"].ToString(),
                Identity = context.Request.Headers["Remote-User"].ToString(),
                FetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString(),
            });
            await next(context);
        });
        _app.MapGet("/.well-known/dock-app.json", (HttpContext http) =>
        {
            if (ManifestRedirect)
            {
                return Results.Redirect("/manifest.json");
            }

            http.Response.Headers.CacheControl = "max-age=300";
            http.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Text(Manifest, ManifestContentType);
        });
        _app.MapGet("/dock/icon-192.png", () => Results.Bytes(Png, "image/png"));
        _app.MapGet("/dock/section/{name}", (string name) => SectionIcons.TryGetValue(name, out var icon) ? Results.Bytes(icon.Bytes, icon.Type) : Results.NotFound());
        _app.MapGet("/signin", (HttpContext http) => Page(http, "Sign in"));
        _app.MapGet("/", (HttpContext http) => RootRedirects > 0 ? Results.Redirect(RedirectTarget) : Page(http, "Home"));
        _app.MapGet("/hop/{n:int}", (int n) => Results.Redirect(n <= 1 ? "/" : $"/hop/{n - 1}"));
        // Like SHIP's sign-in for a frame: a relative redirect, with no CSP of its own, to a page that has one.
        _app.MapGet("/to-own-window", () => Results.Redirect("in-own-window?page=/signin"));
        _app.MapGet("/connect/dock", (HttpContext http) =>
        {
            http.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            http.Response.Headers.XFrameOptions = "DENY";
            var q = http.Request.Query;
            return Results.Content(
                $"<!doctype html><title>Approve</title><form method=post><input type=hidden name=return_uri value=\"{Esc(q["return_uri"])}\">" +
                $"<input type=hidden name=state value=\"{Esc(q["state"])}\"><input type=hidden name=host_origin value=\"{Esc(q["host_origin"])}\">" +
                $"<input type=hidden name=capabilities value=\"{Esc(q["capabilities"])}\"><p>Dock into {Esc(q["host_origin"])}?</p><button>Approve</button></form>",
                "text/html");
        });
        _app.MapPost("/connect/dock", async (HttpContext http) =>
        {
            var form = await http.Request.ReadFormAsync();
            FrameAncestors.Add(form["host_origin"].ToString());
            var target = $"{form["return_uri"]}?state={Uri.EscapeDataString(form["state"].ToString())}&result=allowed&capabilities={Uri.EscapeDataString(form["capabilities"].ToString())}";
            http.Response.StatusCode = StatusCodes.Status303SeeOther;
            http.Response.Headers.Location = target;
        });
        _app.MapGet("/fake-dock-app.js", () => Results.Text(File.ReadAllText(ScriptPath), "text/javascript"));
        _app.MapFallback((HttpContext http) => Page(http, http.Request.Path.Value!.Trim('/') is { Length: > 0 } page ? page : "Home"));
        _app.StartAsync().GetAwaiter().GetResult();
        Handler = listenUrl is null ? _app.GetTestServer().CreateHandler() : new HttpClientHandler();
    }

    /// <summary>The app's own script, next to the tests.</summary>
    public static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "Dock", "fake-dock-app.js");

    /// <summary>The app, for <c>DockFetchSettings</c>; whatever host a request names, it reaches this app.</summary>
    public HttpMessageHandler Handler { get; }

    public ConcurrentQueue<FakeDockRequest> Requests { get; } = new();

    /// <summary>What <c>/dock/section/&lt;name&gt;</c> answers; anything else there is a 404.</summary>
    public ConcurrentDictionary<string, (byte[] Bytes, string Type)> SectionIcons { get; } = new();

    public string Manifest { get; set; } = DefaultManifest;

    public string ManifestContentType { get; set; } = "application/json; charset=utf-8";

    public bool ManifestRedirect { get; set; }

    /// <summary>Host origins its embed page may be framed by.</summary>
    public ConcurrentBag<string> FrameAncestors { get; } = [];

    /// <summary>Above 0, <c>/</c> redirects to <see cref="RedirectTarget"/>.</summary>
    public int RootRedirects { get; set; }

    public string RedirectTarget { get; set; } = "/signin";

    /// <summary>The embed page's frame-ancestors without paired hosts, for tests that want something else.</summary>
    public string? CspOverride { get; set; }

    /// <summary>What its pages send as X-Frame-Options, if anything.</summary>
    public string? FrameOptions { get; set; }

    /// <summary>The status of its pages: 502 is a reverse proxy's while the app restarts.</summary>
    public int PageStatus { get; set; } = StatusCodes.Status200OK;

    /// <summary>Pages that refuse every frame (<c>frame-ancestors 'none'</c>), whoever is paired.</summary>
    public HashSet<string> RefusedPaths { get; } = [];

    private IResult Page(HttpContext http, string title)
    {
        if (RefusedPaths.Contains(http.Request.Path.Value ?? string.Empty))
        {
            http.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        }
        else if (CspOverride is { } csp)
        {
            if (csp.Length > 0)
            {
                http.Response.Headers.ContentSecurityPolicy = csp;
            }
        }
        else
        {
            http.Response.Headers.ContentSecurityPolicy = "script-src 'self'; frame-ancestors 'self' " + string.Join(' ', FrameAncestors.Distinct());
        }

        if (FrameOptions is { } options)
        {
            http.Response.Headers.XFrameOptions = options;
        }

        var hosts = Esc(string.Join(' ', FrameAncestors.Distinct()));
        return Results.Content(
            $"<!doctype html><title>{Esc(title)}</title><script src=\"/fake-dock-app.js\" data-hosts=\"{hosts}\"></script><h1>{Esc(title)}</h1>" +
            "<p><a href=\"/\">Home</a> · <a href=\"/me\">My profile</a> · <a href=\"/people\">People</a></p>", "text/html; charset=utf-8", statusCode: PageStatus);
    }

    private static string Esc(string? value) => System.Net.WebUtility.HtmlEncode(value ?? string.Empty);

    /// <summary>A 1x1 PNG.</summary>
    internal static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    public const string DefaultManifest = """
        {
          "manifestVersion": 1,
          "supportedVersions": [1],
          "id": "test.fake.ship",
          "name": "Fake SHIP",
          "version": "1.0.0",
          "description": "A Dock app for tests.",
          "icons": [{ "src": "/dock/icon-192.png", "sizes": "192x192", "type": "image/png" }],
          "embed": { "url": "/", "sameSiteRequired": true, "permissions": ["clipboard-write", "camera"], "sandbox": ["allow-downloads", "allow-top-navigation"] },
          "capabilities": ["theme", "navigate", "sections", "badge", "search", "shortcuts", "telepathy"],
          "sections": [
            { "id": "home", "label": "Home", "path": "/" },
            { "id": "admin", "label": "Admin", "path": "/admin", "requires": "admin" }
          ],
          "search": { "maxResults": 5, "timeoutMs": 500, "minQueryLength": 2 },
          "pairing": { "url": "/connect/dock" }
        }
        """;

    public async ValueTask DisposeAsync()
    {
        Handler.Dispose();
        await _app.DisposeAsync();
    }
}

public sealed record FakeDockRequest(string Method, string PathAndQuery, string Cookie, string Authorization, string FetchDest)
{
    public string FetchSite { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public string ForwardedHost { get; init; } = string.Empty;
    public string ForwardedProto { get; init; } = string.Empty;
    public string ForwardedFor { get; init; } = string.Empty;
    public string Identity { get; init; } = string.Empty;
}

/// <summary>Hands requests to the fake app without letting each fetch's HttpClient dispose it.</summary>
internal sealed class KeptHandler(HttpMessageHandler inner) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _invoker.SendAsync(request, cancellationToken);
}
