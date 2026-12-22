using Microsoft.Extensions.Primitives;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Path mode (<see cref="GateRoute.PathPrefix"/>): keeps an app's redirects and cookies under its prefix on HomePort's
/// host. Only headers change; page bodies are never rewritten (that's fragile), which is why the tab editor tests the
/// app's links instead (<see cref="AppAddressTest"/>).
/// </summary>
internal static class GatePathPrefix
{
    public static void Apply(HttpContext http, GateRoute route)
    {
        if (route.PathPrefix is not { } prefix)
        {
            return;
        }

        var headers = http.Response.Headers;
        var publicOrigin = $"{http.Request.Scheme}://{http.Request.Host.ToUriComponent()}";
        if (headers.Location.ToString() is { Length: > 0 } location)
        {
            headers.Location = Location(location, prefix, route.StripPathPrefix, publicOrigin, route.Backend);
        }

        if (headers.SetCookie.Count > 0)
        {
            headers.SetCookie = new StringValues([.. headers.SetCookie.Select(field => CookiePath(field ?? string.Empty, prefix, route.StripPathPrefix))]);
        }
    }

    /// <summary>
    /// A redirect as people must follow it: a path at the app's root (<c>/login</c>) or an absolute URL on the app's own
    /// backend address or on the public host becomes a path under the prefix on the public host. With the prefix kept
    /// (the app knows its base URL) a path already under it stays as it is. Anything else (another site, a relative
    /// path) is left alone.
    /// </summary>
    internal static string Location(string location, string prefix, bool strip, string publicOrigin, Uri backend)
    {
        if (Uri.TryCreate(location, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            var onBackend = string.Equals(absolute.Authority, backend.Authority, StringComparison.OrdinalIgnoreCase);
            var onPublic = string.Equals(Hosting.SecurityHeaders.Origin(absolute), publicOrigin, StringComparison.OrdinalIgnoreCase);
            return onBackend || onPublic ? publicOrigin + UnderPrefix(absolute.PathAndQuery + absolute.Fragment, prefix, strip && onBackend) : location;
        }

        return location.StartsWith('/') && !location.StartsWith("//", StringComparison.Ordinal) && !location.StartsWith("/\\", StringComparison.Ordinal)
            ? UnderPrefix(location, prefix, strip)
            : location;
    }

    /// <summary>
    /// A cookie's <c>Path</c> under the prefix: with the prefix stripped, the app's path is put under it (<c>/</c> becomes
    /// <c>/jellyfin</c>); with it kept, a path outside it becomes the prefix. So an app's cookies never reach HomePort's own
    /// pages or another app's. A cookie without a <c>Path</c> already defaults to the page's folder, under the prefix.
    /// </summary>
    internal static string CookiePath(string field, string prefix, bool strip)
    {
        var parts = field.Split(';');
        for (var i = 1; i < parts.Length; i++)
        {
            var attribute = parts[i].Trim();
            if (!attribute.StartsWith("path=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = attribute[5..].Trim();
            var mapped = strip
                ? prefix + (path is "" or "/" ? string.Empty : path.StartsWith('/') ? path.TrimEnd('/') : "/" + path)
                : IsUnder(path, prefix) ? path : prefix;
            parts[i] = " Path=" + mapped;
        }

        return string.Join(';', parts);
    }

    private static string UnderPrefix(string pathAndQuery, string prefix, bool strip) =>
        !strip && IsUnder(pathAndQuery, prefix) ? pathAndQuery : prefix + pathAndQuery;

    /// <summary><paramref name="path"/> (perhaps with a query) is the prefix or below it, by whole segments, ignoring case.</summary>
    internal static bool IsUnder(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == prefix.Length || path[prefix.Length] is '/' or '?' or '#');
}
