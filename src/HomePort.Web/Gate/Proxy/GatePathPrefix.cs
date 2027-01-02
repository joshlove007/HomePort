using HomePort.Web.Hosting;
using Microsoft.Extensions.Primitives;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Path mode (<see cref="GateRoute.PathPrefix"/>): keeps an app's redirects and cookies under its prefix on HomePort's
/// host. Only headers change; page bodies are never rewritten (that's fragile), which is why the tab editor tests the
/// app's links instead (<see cref="AppAddressTest"/>).
/// </summary>
internal static class GatePathPrefix
{
    /// <summary>The <c>__Host-</c> prefix: such a cookie must have <c>Path=/</c>, so it can't be kept under a prefix.</summary>
    public const string HostCookiePrefix = "__Host-";

    private static readonly char[] ControlsAndSpace = [.. Enumerable.Range(0, 33).Select(c => (char)c)];

    /// <summary>Rewrites the headers; returns the names of the <c>__Host-</c> cookies it dropped (never their values).</summary>
    public static List<string> Apply(HttpContext http, GateRoute route)
    {
        var dropped = new List<string>();
        if (route.PathPrefix is not { } prefix)
        {
            return dropped;
        }

        var headers = http.Response.Headers;
        if (headers.Location.ToString() is { Length: > 0 } location)
        {
            var requestPath = http.Request.Path.ToUriComponent() + http.Request.QueryString.ToUriComponent();
            headers.Location = Location(location, prefix, route.StripPathPrefix, PublicOrigin(http), route.Backend, requestPath, RequestOrigin(http));
        }

        if (headers.SetCookie.Count > 0)
        {
            var kept = new List<string>();
            foreach (var field in headers.SetCookie)
            {
                if (CookiePath(field ?? string.Empty, prefix, route.StripPathPrefix, route.Backend.AbsolutePath.TrimEnd('/')) is { } rewritten)
                {
                    kept.Add(rewritten);
                }
                else
                {
                    // A nameless cookie's "name" is part of its value, which is never logged.
                    var pair = (field ?? string.Empty).Split(';', 2)[0];
                    dropped.Add(pair.Split('=', 2) is [var name, _] && name.Trim().Length > 0 ? name.Trim() : "(nameless)");
                }
            }

            headers.SetCookie = new StringValues([.. kept]);
        }

        return dropped;
    }

    /// <summary>
    /// HomePort's origin as people have it: that of its saved address when the request is for that host, because a proxy may leave the
    /// port out of <c>Host</c>. Another name or address of HomePort's (at home, or an extra host) stays as it was asked for.
    /// </summary>
    internal static string PublicOrigin(HttpContext http) =>
        Uri.TryCreate(http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http), UriKind.Absolute, out var portal) &&
        portal.Scheme == http.Request.Scheme && GateSettings.NormalizeHostName(portal.HostName().Trim('[', ']')) == GateSettings.NormalizeHostName(http.Request.HostName().Trim('[', ']'))
            ? SecurityHeaders.Origin(portal)
            : RequestOrigin(http);

    private static string RequestOrigin(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host.ToUriComponent()}";

    /// <summary>
    /// A redirect as people must follow it: a path at the app's root (<c>/login</c>) or an absolute URL on the app's own
    /// backend address or on the public host becomes a path under the prefix on the public host. With the prefix kept
    /// (the app knows its base URL) a path already under it stays as it is. A backend with a base path
    /// (<c>http://upstream/base/</c>) gets it back on every forwarded request, so a redirect under it loses it first
    /// (<c>http://upstream/base/login</c> is <c>/login</c> to the app); one on the backend outside it can't be reached
    /// through the gate and is left alone. A relative redirect (<c>../login</c>, <c>next</c>) and dot segments
    /// (<c>/web/../../login</c>) are resolved against the address the app answered first, as the browser would, so
    /// they can't climb out of the prefix, keeping doubled slashes as browsers do. One that can't be read becomes the app's
    /// start page under the prefix. Anything else (another site) is left alone. As browsers read it, a backslash counts as
    /// a slash only before the query; the query and fragment are kept as the app sent them.
    /// </summary>
    /// <param name="requestPath">The public path (and query) of the request the redirect answers, such as <c>/app/logout</c>.</param>
    /// <param name="askedFor">HomePort's origin as the app saw it, when that isn't <paramref name="publicOrigin"/>: a proxy left the port out.</param>
    internal static string Location(string location, string prefix, bool strip, string publicOrigin, Uri backend, string requestPath, string? askedFor = null)
    {
        var basePath = backend.AbsolutePath.TrimEnd('/');
        // Read it as browsers do: tabs and newlines anywhere are dropped, spaces and control characters around it too.
        var url = location.Replace("\t", "").Replace("\r", "").Replace("\n", "").Trim(ControlsAndSpace);
        // Scheme-relative (//host/path, or /\host as browsers read it): resolve it as the browser would, so one pointing
        // at the backend or the public host is rewritten like an absolute URL. Any other host is left alone.
        var schemeRelative = url.Length > 1 && url[0] is '/' or '\\' && url[1] is '/' or '\\';
        var resolved = schemeRelative
            ? publicOrigin[..publicOrigin.IndexOf(':')] + "://" + SlashesBeforeQuery(url[2..])
            : url;

        if (Uri.TryCreate(resolved, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            // The same host and port, whatever the scheme: //upstream:80/ on an https page names http://upstream/ too.
            var onBackend = string.Equals(absolute.Authority, backend.Authority, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(absolute.Host, backend.Host, StringComparison.OrdinalIgnoreCase) && absolute.Port == backend.Port);
            var origin = SecurityHeaders.Origin(absolute);
            var onPublic = string.Equals(origin, publicOrigin, StringComparison.OrdinalIgnoreCase) || string.Equals(origin, askedFor, StringComparison.OrdinalIgnoreCase);
            if (onBackend)
            {
                return WithoutBase(PathAsSent(absolute, resolved), basePath) is { } appPath
                    ? publicOrigin + UnderPrefix(appPath, prefix, strip)
                    : location;
            }

            return onPublic ? publicOrigin + UnderPrefix(PathAsSent(absolute, resolved), prefix, strip: false) : location;
        }

        // The address the app answered, as it saw it (prefix stripped or not, under the backend's base path).
        var backendOrigin = backend.GetLeftPart(UriPartial.Authority);
        var appRequest = strip && IsUnder(requestPath, prefix) ? requestPath[prefix.Length..] : requestPath;
        var answered = new Uri(backendOrigin + basePath + (appRequest.StartsWith('/') ? appRequest : "/" + appRequest));
        // A path (/login, or \login as browsers read it) is built by hand: on Linux "/login" alone parses as a file path.
        Uri? target = null;
        var found = !schemeRelative && (url.StartsWith('/') || url.StartsWith('\\')
            ? Uri.TryCreate(backendOrigin + "/" + url[1..], UriKind.Absolute, out target)
            : Uri.TryCreate(answered, url, out target));
        if (!found || target is null)
        {
            // Nothing a browser could be trusted to read the same way: the app's start page instead.
            return prefix + "/";
        }

        if (target.Scheme is not ("http" or "https") || target.Authority != answered.Authority)
        {
            return location;
        }

        var path = PathAsSent(target, url);
        return UnderPrefix(WithoutBase(path, basePath) ?? path, prefix, strip);
    }

    /// <summary>Backslashes as slashes up to the query (<c>\\a\\b?x=\\y</c> is <c>/a/b?x=\\y</c>), as browsers read a URL.</summary>
    private static string SlashesBeforeQuery(string url) =>
        url.IndexOfAny(['?', '#']) is var end and >= 0 ? url[..end].Replace('\\', '/') + url[end..] : url.Replace('\\', '/');

    /// <summary>
    /// <paramref name="target"/>'s path with the query and fragment exactly as <paramref name="sent"/> has them: .NET
    /// escapes a backslash there (<c>%5C</c>), browsers don't. A bare <c>#part</c> keeps the page's own query.
    /// </summary>
    private static string PathAsSent(Uri target, string sent)
    {
        if (sent.IndexOfAny(['?', '#']) is not (var at and >= 0))
        {
            return target.PathAndQuery + target.Fragment;
        }

        var tail = sent[at..];
        return target.AbsolutePath + (at == 0 && tail[0] == '#' ? target.Query : string.Empty) + tail;
    }

    /// <summary>A backend path without the backend's base path (<c>/base/login</c> is <c>/login</c>); null when it isn't under it.</summary>
    private static string? WithoutBase(string path, string basePath) =>
        basePath.Length == 0 ? path
        : !IsUnder(path, basePath) ? null
        : path.Length == basePath.Length || path[basePath.Length] != '/' ? "/" + path[basePath.Length..]
        : path[basePath.Length..];

    /// <summary>
    /// A cookie's <c>Path</c> under the prefix, so an app's cookies never reach HomePort's own pages or another app's: with
    /// the prefix stripped, the app's path is put under it (<c>/</c> becomes <c>/jellyfin</c>); with it kept, a path
    /// outside it becomes the prefix. A cookie without a <c>Path</c> gets the prefix too: its default would be the
    /// request's folder, which for the bare prefix (<c>/jellyfin</c>, <c>/jellyfin?x</c>) is <c>/</c> (RFC 6265 5.1.4).
    /// A backend with a base path (<c>http://upstream/base/</c>) loses it first, as redirects do: <c>Path=/base/web</c> is
    /// <c>/web</c> to the app, and a path outside the base counts as <c>/</c>. Null for a <c>__Host-</c> cookie, which
    /// only works with <c>Path=/</c>, all of HomePort's origin: it's dropped.
    /// </summary>
    internal static string? CookiePath(string field, string prefix, bool strip, string basePath = "")
    {
        if (GateTransforms.SetCookieName(field).StartsWith(HostCookiePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = field.Split(';');
        var hadPath = false;
        for (var i = 1; i < parts.Length; i++)
        {
            var pair = parts[i].Split('=', 2);
            if (!pair[0].Trim().Equals("path", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = pair.Length > 1 ? pair[1].Trim() : string.Empty;
            if (basePath.Length > 0 && path.StartsWith('/'))
            {
                path = WithoutBase(path, basePath) ?? "/";
            }

            var mapped = strip
                ? prefix + (path is "" or "/" ? string.Empty : path.StartsWith('/') ? path.TrimEnd('/') : "/" + path)
                : path.StartsWith('/') && IsUnder(path, prefix) ? path : prefix;
            parts[i] = " Path=" + mapped;
            hadPath = true;
        }

        return hadPath ? string.Join(';', parts) : string.Join(';', parts) + "; Path=" + prefix;
    }

    private static string UnderPrefix(string pathAndQuery, string prefix, bool strip) =>
        !strip && IsUnder(pathAndQuery, prefix) ? pathAndQuery : prefix + pathAndQuery;

    /// <summary><paramref name="path"/> (perhaps with a query) is the prefix or below it, by whole segments, ignoring case.</summary>
    internal static bool IsUnder(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == prefix.Length || path[prefix.Length] is '/' or '?' or '#');
}
