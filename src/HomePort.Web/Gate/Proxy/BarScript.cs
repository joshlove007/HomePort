using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Serves <c>/.homeport/bar.js</c>, the experimental HomePort button (<see cref="BarInjection"/>), on gated hosts whose
/// app has <see cref="GateRoute.InjectBar"/> on, and a 404 on every other gated host. The script is the same for
/// everyone on a host: HomePort's address and the app's name, nothing about the person asking. So it needs no sign-in.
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

    public static bool IsRequest(HttpRequest request) => request.Path.Equals(Path, StringComparison.OrdinalIgnoreCase);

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

        var script = Encoding.UTF8.GetBytes(Build(SignInLinks.PortalBase(http) + "/", route.Host));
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

    /// <summary>The script for one app. Both values are JSON-encoded, which also escapes <c>&lt;</c>, quotes and line separators.</summary>
    internal static string Build(string portalUrl, string appName) =>
        Template.Value.Replace(ConfigToken, JsonSerializer.Serialize(new BarConfig(portalUrl, appName)), StringComparison.Ordinal);

    private sealed record BarConfig(
        [property: JsonPropertyName("portal")] string Portal,
        [property: JsonPropertyName("app")] string App);
}
