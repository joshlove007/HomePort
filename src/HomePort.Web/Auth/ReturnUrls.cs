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
            return returnUrl;
        }

        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || returnUrl.Any(char.IsControl))
        {
            return "/";
        }

        var allowed = new List<string>(settings.ReturnHosts) { http.Request.Host.Host };
        if (http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl && Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal))
        {
            allowed.Add(portal.Host);
        }

        allowed.AddRange(await http.RequestServices.GetRequiredService<SignInReturnHosts>().GetAsync(http, cancellationToken));
        return allowed.Any(pattern => HostMatches(uri.IdnHost, pattern)) ? uri.AbsoluteUri : "/";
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
