using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Gate;

/// <summary>
/// Where a reverse proxy sends someone forward auth turned away: HomePort's sign-in page, with the page they asked for
/// as <c>rd</c> when it is on a host HomePort protects (<see cref="GateSettings.Hosts"/>) or HomePort itself.
/// </summary>
internal static class SignInLinks
{
    /// <summary>HomePort's address as people see it: <see cref="HomePortOptions.PublicUrl"/>, else this request's
    /// scheme and host. While a change waits, a request at the old address gets the old one.</summary>
    public static string PortalBase(HttpContext http)
    {
        // Someone at the server's own address stays there: the public one may be what doesn't work.
        if (!Https.EdgeRequests.IsLocal(http) && http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http) is { Length: > 0 } publicUrl)
        {
            return publicUrl.TrimEnd('/');
        }

        // The Host the proxy called HomePort by. X-Forwarded-Host never counts here: it may be the protected app's host
        // on a forward-auth check, or whatever a client sent through a proxy that passes it on.
        return $"{http.Request.Scheme}://{http.Request.Authority()}{http.Request.PathBase}";
    }

    /// <summary>The absolute sign-in URL, with <c>rd</c> percent-encoded when there is a return URL.</summary>
    public static string SignInUrl(HttpContext http, string? returnUrl) =>
        PortalBase(http) + AuthSetup.SignInPath + (returnUrl is null ? string.Empty : $"?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(returnUrl)}");

    /// <summary>
    /// The URL the browser asked for, or null. Taken from <paramref name="explicitUrl"/> (the native check's <c>rd</c>)
    /// or, only from a trusted proxy, built from the forwarded scheme, <c>X-Forwarded-Host</c> (the request's <c>Host</c>
    /// when there is none) and <c>X-Forwarded-Uri</c> / <c>X-Original-URI</c>. Returned only for protected hosts and
    /// HomePort's public host, so a forwarded host HomePort doesn't know gives no return URL at all.
    /// </summary>
    public static async Task<string?> ReturnUrlAsync(HttpContext http, string? explicitUrl, CancellationToken cancellationToken)
    {
        var candidate = explicitUrl;
        if (string.IsNullOrEmpty(candidate))
        {
            if (!TrustedProxy.IsDirectPeer(http))
            {
                return null;
            }

            var path = FirstValue(http, "X-Forwarded-Uri") ?? FirstValue(http, "X-Original-URI");
            if (path is null || !ReturnUrls.IsLocalPath(path))
            {
                return null;
            }

            // A forwarded host that isn't usable gives no return URL, rather than falling back to HomePort's own Host.
            var host = http.Request.Headers.ContainsKey("X-Forwarded-Host") ? TrustedProxy.ForwardedHost(http) : http.Request.Authority();
            if (string.IsNullOrEmpty(host))
            {
                return null;
            }

            candidate = $"{http.Request.Scheme}://{host}{path}";
        }

        if (candidate.Length > 4000 || candidate.Any(char.IsControl) ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !uri.HasValidHost())
        {
            return null;
        }

        return await IsProtectedAsync(http, uri.HostName(), cancellationToken) ? candidate : null;
    }

    private static async Task<bool> IsProtectedAsync(HttpContext http, string host, CancellationToken cancellationToken)
    {
        if (http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl &&
            Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) &&
            string.Equals(portal.HostName(), host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var gate = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return gate.Hosts.Any(pattern => ReturnUrls.HostMatches(host, pattern));
    }

    private static string? FirstValue(HttpContext http, string header) =>
        http.Request.Headers[header] is { Count: > 0 } values && values[0] is { Length: > 0 } value ? value : null;
}
