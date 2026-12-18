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
    /// <summary>HomePort's address as people see it: <see cref="HomePortOptions.PublicUrl"/>, else this request's scheme and host.</summary>
    public static string PortalBase(HttpContext http)
    {
        if (http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl)
        {
            return publicUrl.TrimEnd('/');
        }

        // A trusted proxy that sent X-Forwarded-Host made Request.Host the protected app's host; the host it called
        // HomePort by is kept in X-Original-Host.
        var host = http.Request.Host.Value;
        if (TrustedProxy.IsDirectPeer(http) && http.Request.Headers["X-Original-Host"].ToString() is { Length: > 0 } original && HostString.FromUriComponent(original) is { HasValue: true } parsed &&
            parsed.Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']'))
        {
            host = parsed.Value;
        }

        return $"{http.Request.Scheme}://{host}{http.Request.PathBase}";
    }

    /// <summary>The absolute sign-in URL, with <c>rd</c> percent-encoded when there is a return URL.</summary>
    public static string SignInUrl(HttpContext http, string? returnUrl) =>
        PortalBase(http) + AuthSetup.SignInPath + (returnUrl is null ? string.Empty : $"?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(returnUrl)}");

    /// <summary>
    /// The URL the browser asked for, or null. Taken from <paramref name="explicitUrl"/> (the native check's <c>rd</c>)
    /// or, only from a trusted proxy, built from the forwarded scheme and host and <c>X-Forwarded-Uri</c> /
    /// <c>X-Original-URI</c>. Returned only for protected hosts and HomePort's public host.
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

            candidate = $"{http.Request.Scheme}://{http.Request.Host}{path}";
        }

        if (candidate.Length > 4000 || candidate.Any(char.IsControl) ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return await IsProtectedAsync(http, uri.IdnHost, cancellationToken) ? candidate : null;
    }

    private static async Task<bool> IsProtectedAsync(HttpContext http, string host, CancellationToken cancellationToken)
    {
        if (http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl &&
            Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) &&
            string.Equals(portal.IdnHost, host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var gate = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return gate.Hosts.Any(pattern => ReturnUrls.HostMatches(host, pattern));
    }

    private static string? FirstValue(HttpContext http, string header) =>
        http.Request.Headers[header] is { Count: > 0 } values && values[0] is { Length: > 0 } value ? value : null;
}
