using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Sso;

/// <summary>
/// The cookies HomePort sets for other apps at sign-in (<c>jellyfin_credentials</c>, Seerr's <c>connect.sid</c>). They
/// only exist so apps on sibling subdomains can read them, so they are written only when the admin set
/// <c>HomePort__CookieDomain</c>, on that domain and the portal host (<see cref="CompatCookies"/>), script-readable and for
/// <c>rememberMeDays</c> as docs/spec/auth-and-sso.md §4.2 says.
/// </summary>
internal static class SsoCookies
{
    public static bool CanSet(HttpContext http) =>
        !string.IsNullOrWhiteSpace(http.RequestServices.GetRequiredService<HomePortOptions>().CookieDomain);

    public static async Task<DateTimeOffset> ExpiresAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var signin = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        return http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow() + signin.RememberedLifetime;
    }

    public static async Task SetAsync(HttpContext http, string name, string value, CancellationToken cancellationToken) =>
        CompatCookies.Append(http, name, value, await ExpiresAsync(http, cancellationToken), scriptReadable: true);

    public static void Delete(HttpContext http, string name) => CompatCookies.Delete(http, name);

    /// <summary>The browser's address as HomePort sees it (after trusted proxies), for the apps' <c>X-Forwarded-For</c>.</summary>
    public static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();
}
