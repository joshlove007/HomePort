using HomePort.Web.Hosting;

namespace HomePort.Web.Auth;

/// <summary>
/// Other features' lists of hosts the sign-in page may return to, for example the hosts a forward-auth gate protects.
/// Register from your own <c>&lt;Feature&gt;Setup</c>: <c>builder.SignInReturnHosts().Add((http, ct) => ...)</c>.
/// </summary>
public sealed class SignInReturnHosts
{
    private readonly List<Func<HttpContext, CancellationToken, Task<IEnumerable<string>>>> _sources = [];

    public void Add(Func<HttpContext, CancellationToken, Task<IEnumerable<string>>> source) => _sources.Add(source);

    internal async Task<IReadOnlyList<string>> GetAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var hosts = new List<string>();
        foreach (var source in _sources)
        {
            hosts.AddRange(await source(http, cancellationToken));
        }

        return hosts;
    }
}

/// <summary>
/// Where to go after signing in (<c>?rd=</c>): a path on HomePort, or an http(s) URL on HomePort's own host, a host in
/// <see cref="SigninSettings.ReturnHosts"/> or one another feature registered. Anything else goes to the home page, so
/// the sign-in page can't be used to send people to someone else's site.
/// </summary>
internal static class ReturnUrls
{
    public static async Task<string> ResolveAsync(HttpContext http, string? returnUrl, SigninSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        returnUrl = returnUrl.Trim();
        if (IsLocalPath(returnUrl))
        {
            return PageOrHome(http.Request, returnUrl);
        }

        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || returnUrl.Any(char.IsControl) || !uri.HasValidHost())
        {
            return "/";
        }

        var allowed = new List<string>(settings.ReturnHosts) { http.Request.HostName() };
        var portal = http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl && Uri.TryCreate(publicUrl, UriKind.Absolute, out var parsed) ? parsed : null;
        if (portal is not null)
        {
            allowed.Add(portal.HostName());
        }

        allowed.AddRange(await http.RequestServices.GetRequiredService<SignInReturnHosts>().GetAsync(http, cancellationToken));
        if (!allowed.Any(pattern => HostMatches(uri.HostName(), pattern)))
        {
            return "/";
        }

        // HomePort's own address written out is a path on it, whatever its host is reached as.
        var path = uri.PathAndQuery + uri.Fragment;
        var (own, ownPort) = (http.Request.HostName(), http.Request.Host.Port);
        if (IsHost(uri, own) && (ownPort is { } port ? uri.Port == port : uri.IsDefaultPort))
        {
            return IsLocalPath(path) ? PageOrHome(http.Request, path) : "/";
        }

        return (IsHost(uri, own) || IsHost(uri, portal?.HostName())) && !IsPage(http.Request, path) ? "/" : uri.AbsoluteUri;
    }

    /// <summary><paramref name="localPath"/> if it's a page to return to (<see cref="IsPage"/>), else the home page.</summary>
    public static string PageOrHome(HttpRequest request, string localPath) => IsPage(request, localPath) ? localPath : "/";

    /// <summary>
    /// Whether <paramref name="localPath"/> is somewhere to go after signing in: a page, or an address that leads to
    /// another site (<see cref="LeavesHomePort"/>). HomePort's API and downloads aren't pages, however the address is
    /// written: as the browser reads it, or decoded further on the way.
    /// </summary>
    public static bool IsPage(HttpRequest request, string localPath)
    {
        if (LeavesHomePort(request, localPath))
        {
            return true;
        }

        var pathBase = PathBaseOf(request);
        var path = PathOf(localPath);
        for (var round = 0; round < 5; round++)
        {
            if (PassesThroughApi(pathBase, path))
            {
                return false;
            }

            var decoded = Uri.UnescapeDataString(path);
            if (decoded == path)
            {
                return true;
            }

            path = decoded;
        }

        return false;
    }

    /// <summary>
    /// The few addresses on HomePort that send the browser on to another host: the gate's handshakes, a tab that opens
    /// elsewhere, and the starts of single sign-on, of confirming with it, and of linking Trakt. Written plainly only:
    /// with dot segments, backslashes or encoded slashes it isn't one, except for a slash in a tab's name.
    /// </summary>
    public static bool LeavesHomePort(HttpRequest request, string localPath)
    {
        var raw = PathOf(localPath);
        if (!IsLocalPath(localPath) || raw.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        // "AC/DC" is /tab/AC%2FDC, and still a tab's page when a proxy decodes the slash.
        var slashes = raw.Split('/');
        if (slashes.Length > 2 && slashes[^2].Equals("tab", StringComparison.OrdinalIgnoreCase))
        {
            raw = string.Join('/', slashes[..^1]) + "/" + TabName(slashes[^1]);
        }

        string[] path = [.. raw.Split('/').Skip(1).Select(Uri.UnescapeDataString)];
        if (path.Any(segment => segment.Length == 0 || segment.AsSpan().ContainsAny('/', '\\') || Uri.UnescapeDataString(segment) is "." or ".."))
        {
            return false;
        }

        var pathBase = PathBaseOf(request);
        path = StartsWith(path, pathBase) ? path[pathBase.Length..] : path;
        return path.Length switch
        {
            2 when Is(path, 0, "gate") => Is(path, 1, "handshake") || Is(path, 1, "jellyfin"),
            2 => Is(path, 0, "tab"),
            3 when Is(path, 0, "oidc") => Is(path, 2, "confirm"),
            4 => Is(path, 0, "api") && Is(path, 1, "v2") && Is(path, 2, "oauth") && Is(path, 3, "trakt"),
            5 => Is(path, 0, "api") && Is(path, 1, "v2") && Is(path, 2, "oidc") && Is(path, 4, "authorize"),
            _ => false,
        };
    }

    // The name with its slashes left out, or as it is when what's around them isn't plain text.
    private static string TabName(string segment)
    {
        var parts = Uri.UnescapeDataString(segment).Split('/');
        return parts.Any(part => part.Length == 0 || part.Contains('\\', StringComparison.Ordinal) || Uri.UnescapeDataString(part) is "." or ".." ||
                                 Uri.UnescapeDataString(part).AsSpan().ContainsAny('/', '\\'))
            ? segment
            : string.Concat(parts.Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// Whether a browser on HomePort would take <paramref name="url"/> to HomePort's own API (<see cref="IsPage"/>): as a
    /// path, or as a full address on this host or the public one, in any form browsers accept.
    /// </summary>
    public static bool OpensOwnApi(HttpRequest request, string? publicUrl, string url)
    {
        var end = url.IndexOfAny(['?', '#']);
        var flat = (end < 0 ? url : url[..end]).Trim().Replace('\\', '/');
        var scheme = flat.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? 6 : flat.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
        var rest = flat[scheme..];

        // https:/api and https:api are paths too, on a page with the same scheme.
        if (!rest.StartsWith("//", StringComparison.Ordinal))
        {
            if (!IsPage(request, "/" + rest.TrimStart('/')))
            {
                return true;
            }

            if (scheme == 0)
            {
                return false;
            }
        }

        rest = rest.TrimStart('/');
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var path = slash < 0 ? "/" : rest[slash..];
        if (IsPage(request, path))
        {
            return false;
        }

        // An address whose host can't be told could be anywhere.
        return !Uri.TryCreate((scheme == 5 ? "http://" : "https://") + (slash < 0 ? rest : rest[..slash]), UriKind.Absolute, out var opened) || !opened.HasValidHost() ||
               (IsHost(opened, request.HostName()) && (request.Host.Port is { } port ? opened.Port == port : opened.IsDefaultPort)) ||
               (Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) && IsHost(opened, portal.HostName()) && (opened.Port == portal.Port || (portal.IsDefaultPort && opened.IsDefaultPort)));
    }

    // Whether the path is, or on its way through dot segments ever was, in HomePort's API or its audit download.
    private static bool PassesThroughApi(string[] pathBase, string path)
    {
        var segments = new List<string>();
        foreach (var part in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            // Browsers read %2e as a dot here too.
            var segment = Uri.UnescapeDataString(part);
            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
            }
            else if (segment != ".")
            {
                segments.Add(segment);
                string[] here = [.. segments];
                here = StartsWith(here, pathBase) ? here[pathBase.Length..] : here;
                if (Is(here, 0, "api") || (Is(here, 0, "admin") && Is(here, 1, "audit") && Is(here, 2, "export")))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string[] PathBaseOf(HttpRequest request) => (request.PathBase.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool StartsWith(string[] path, string[] start) =>
        path.Length >= start.Length && path.Take(start.Length).SequenceEqual(start, StringComparer.OrdinalIgnoreCase);

    private static bool Is(string[] path, int index, string name) =>
        path.Length > index && string.Equals(path[index], name, StringComparison.OrdinalIgnoreCase);

    private static bool IsHost(Uri uri, string? host) =>
        host is { Length: > 0 } &&
        (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase) || string.Equals(uri.HostName(), host, StringComparison.OrdinalIgnoreCase));

    private static string PathOf(string localPath)
    {
        var end = localPath.IndexOfAny(['?', '#']);
        return end < 0 ? localPath : localPath[..end];
    }

    /// <summary>A path on this site: starts with one <c>/</c>, not <c>//</c> or <c>/\</c> (which browsers treat as another host).</summary>
    public static bool IsLocalPath(string value) =>
        value.StartsWith('/') &&
        !value.StartsWith("//", StringComparison.Ordinal) &&
        !value.StartsWith("/\\", StringComparison.Ordinal) &&
        !value.Any(char.IsControl);

    /// <summary><paramref name="pattern"/> is a host name, or <c>*.example.com</c> / <c>.example.com</c> for any subdomain.</summary>
    public static bool HostMatches(string host, string pattern)
    {
        pattern = pattern.Trim().TrimEnd('.');
        if (pattern.Length == 0)
        {
            return false;
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal) || pattern.StartsWith('.'))
        {
            var suffix = pattern[pattern.IndexOf('.', StringComparison.Ordinal)..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length;
        }

        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
    }
}
