using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Serves <c>/.homeport/bar.js</c>, the HomePort bar (<see cref="BarInjection"/>), on gated hosts whose
/// app has <see cref="GateRoute.InjectBar"/> on, and a 404 on every other gated host. The script is the same for
/// everyone on a host: HomePort's address, the app's host and name and its bar settings, nothing about the person
/// asking. So it needs no sign-in; the person's apps come from <see cref="BarApps"/> when the launcher opens.
/// </summary>
internal static class BarScript
{
    public const string Path = "/.homeport/bar.js";

    private const string ConfigToken = "__HOMEPORT_BAR_CONFIG__";

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(BarScript).Assembly.GetManifestResourceStream("GateBar.js")
            ?? throw new InvalidOperationException("The GateBar.js resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    /// <summary>The app's own part of the path (<see cref="GateRoute.AppPath"/>) is the script's.</summary>
    public static bool IsRequest(PathString appPath) => appPath.Equals(Path, StringComparison.OrdinalIgnoreCase);

    // lanOnly: the script sits behind a LAN-only app or rule, so a shared cache must not replay it to anyone else.
    public static async Task ServeAsync(HttpContext http, GateRoute route, bool lanOnly)
    {
        if (!route.InjectBar)
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        var response = http.Response;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            GatePages.Status(http, StatusCodes.Status405MethodNotAllowed);
            response.Headers.Allow = "GET, HEAD";
            return;
        }

        var script = Encoding.UTF8.GetBytes(Build(SignInLinks.PortalBase(http), route, route.PublicBase(http.Request.Scheme, http.Request.Host)));
        var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(script))[..16]}\"";
        var headers = response.Headers;
        headers.ContentType = "text/javascript; charset=utf-8";
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = lanOnly ? "private, max-age=3600" : "public, max-age=3600";
        headers.ETag = etag;
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (http.Request.Headers.IfNoneMatch.ToString().Split(',', StringSplitOptions.TrimEntries).Contains(etag, StringComparer.Ordinal))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        headers.ContentLength = script.Length;
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await response.Body.WriteAsync(script, http.RequestAborted);
        }
    }

    /// <summary>The script for one app (<paramref name="portalBase"/> without a trailing slash).</summary>
    internal static string Build(string portalBase, GateRoute route, string? appBase = null)
    {
        var app = route.PathPrefix is { } path ? $"path={Uri.EscapeDataString(path)}" : $"host={Uri.EscapeDataString(route.Host)}";
        return Build(new BarConfig(
            portalBase + "/",
            route.Host,
            AppName(route.PathPrefix is { } prefix ? prefix[(prefix.LastIndexOf('/') + 1)..] : route.Host),
            route.BarStyle == GateBarStyle.TopBar ? "top" : "pill",
            !route.BarOverlapsPage,
            $"{portalBase}{BarApps.Path}?{app}",
            portalBase + "/account",
            $"{portalBase}{BarApps.ThemePath}?{app}",
            portalBase + Auth.SignOutEndpoints.SignOutPath,
            (appBase ?? (route.PathPrefix is { } pathPrefix ? portalBase + pathPrefix : BarApps.OriginFor(route.Host, new Uri(portalBase)))) + BarProfile.ProfilePath));
    }

    /// <summary>Every value is JSON-encoded, which also escapes <c>&lt;</c>, quotes and line separators.</summary>
    internal static string Build(BarConfig config) =>
        Template.Value.Replace(ConfigToken, JsonSerializer.Serialize(config), StringComparison.Ordinal);

    /// <summary>Changes with everything the script holds for an app, for the tag's <c>?v=</c> (see <see cref="BarInjection.Tag"/>).</summary>
    internal static string Version(GateRoute route) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{route.Host}{route.PathPrefix}|{route.BarStyle}|{route.BarOverlapsPage}|{route.PortalOrigin}|{TemplateHash.Value}")))[..12];

    private static readonly Lazy<string> TemplateHash = new(() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Template.Value)))[..12]);

    /// <summary>
    /// The name the top bar shows for an app: its host's first label in words (<c>home-assistant.example.com</c> is "Home
    /// Assistant"). Gated apps have no name of their own, and a tab's name would tell anyone who loads the script which
    /// tabs exist.
    /// </summary>
    internal static string AppName(string host)
    {
        var label = host.Split('.')[0];
        var words = label.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).Select(word => char.ToUpperInvariant(word[0]) + word[1..]);
        return string.Join(' ', words) is { Length: > 0 } name ? name : host;
    }

    internal sealed record BarConfig(
        [property: JsonPropertyName("portal")] string Portal,
        [property: JsonPropertyName("app")] string App,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("style")] string Style,
        [property: JsonPropertyName("pushDown")] bool PushDown,
        [property: JsonPropertyName("apps")] string Apps,
        [property: JsonPropertyName("account")] string Account,
        [property: JsonPropertyName("theme")] string Theme,
        [property: JsonPropertyName("signOut")] string SignOut,
        [property: JsonPropertyName("profile"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Profile = null);
}
