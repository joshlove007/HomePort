using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;

namespace HomePort.Web.Pwa;

/// <summary>
/// The installable app's one route, <c>/sw.js</c>: the service worker, or, with the app turned off, a worker that
/// removes itself. The manifest, icons and offline page are static files. The worker's address never changes, so
/// browsers can always check it for a new version; its cache name carries <see cref="Version"/>, which changes with
/// every build and every change to the worker, so a new release starts a fresh cache. The worker handles only
/// HomePort's own paths (<see cref="OwnSegments"/>), an allow-list that doesn't change as apps come and go, so it never
/// needs to know the gate's path-mode apps and a copy that's out of date can't answer for one.
/// </summary>
internal static class PwaEndpoints
{
    public const string WorkerPath = "/sw.js";
    public const string OfflinePath = "/pwa/offline.html";

    private const string VersionToken = "__HOMEPORT_SW_VERSION__";
    private const string OwnToken = "__HOMEPORT_SW_OWN__";

    private static readonly Lazy<string> Template = new(() => Resource("PwaWorker.js"));
    private static readonly Lazy<string> OffTemplate = new(() => Resource("PwaWorkerOff.js"));

    /// <summary>A short hash of the app's build and the worker's own text.</summary>
    public static string Version { get; } = ComputeVersion();

    /// <summary>The worker's text with an empty allow-list (only the root page), for checks of the script itself.</summary>
    internal static string Worker => WorkerFor([]);

    /// <summary>The worker, handling only the root page and paths under <paramref name="ownSegments"/> (lower case).</summary>
    internal static string WorkerFor(IEnumerable<string> ownSegments) =>
        Template.Value.Replace(VersionToken, Version, StringComparison.Ordinal)
            .Replace(OwnToken, System.Text.Json.JsonSerializer.Serialize(ownSegments.Select(segment => segment.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToList()), StringComparison.Ordinal);

    /// <summary>
    /// HomePort's own first path segments, the worker's allow-list: every one HomePort answers itself
    /// (<see cref="Gate.Proxy.AppSlugs.Reserved"/>), which a path-mode app can never take, except <c>apps</c>, where
    /// path-mode apps whose name is one of HomePort's live (<c>/apps/admin</c>).
    /// </summary>
    internal static IEnumerable<string> OwnSegments(IServiceProvider services) =>
        Gate.Proxy.AppSlugs.Reserved(services).Where(segment => !segment.Equals(Gate.Proxy.AppSlugs.FallbackSegment, StringComparison.OrdinalIgnoreCase));

    /// <summary>The worker that unregisters itself, served while the installable app is off.</summary>
    internal static string OffWorker => OffTemplate.Value;

    /// <summary>The origin of <c>HomePort__PublicUrl</c>, the only address the worker is installed on; null when it isn't set.</summary>
    public static string? PortalOrigin(Hosting.HomePortOptions options) =>
        Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url) ? Hosting.SecurityHeaders.Origin(url) : null;

    public static void MapPwaEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet(WorkerPath, ServeAsync);

    private static async Task ServeAsync(HttpContext http, SettingsStore settings)
    {
        var enabled = (await PwaSettings.ReadAsync(settings, http.RequestAborted)).Enabled;
        var headers = http.Response.Headers;
        headers.ContentType = "text/javascript; charset=utf-8";
        // Always asked again: switching the app off must reach browsers at their next check.
        headers.CacheControl = "no-cache, no-store";
        await http.Response.WriteAsync(enabled ? WorkerFor(OwnSegments(http.RequestServices)) : OffWorker, http.RequestAborted);
    }

    private static string ComputeVersion()
    {
        var build = typeof(PwaEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
        var mvid = typeof(PwaEndpoints).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{build}\n{mvid}\n{Template.Value}"));
        return Convert.ToHexStringLower(hash)[..12];
    }

    private static string Resource(string name)
    {
        using var stream = typeof(PwaEndpoints).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The {name} resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
