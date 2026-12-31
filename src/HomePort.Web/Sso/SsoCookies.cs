using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Sso;

/// <summary>
/// The cookies HomePort sets for other apps at sign-in (<c>jellyfin_credentials</c>, Seerr's <c>connect.sid</c>). They
/// only exist so apps on sibling subdomains can read them, so they are written only when the admin set
/// <c>HomePort__CookieDomain</c>, on that domain and the portal host (<see cref="CompatCookies"/>). They expire with the
/// HomePort session the sign-in just started (one day unless "remember me"), not after <c>rememberMeDays</c> as in
/// Organizr. <c>jellyfin_credentials</c> stays script-readable (the plugin reads it), and when Jellyfin is behind the
/// built-in gate its host can also get it host-only (<see cref="Jellyfin.JellyfinHandshake"/>); <c>connect.sid</c> is HttpOnly
/// (docs/spec/auth-and-sso.md §9 item 12).
/// </summary>
internal static class SsoCookies
{
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromDays(1);

    public static bool CanSet(HttpContext http) =>
        !string.IsNullOrWhiteSpace(http.RequestServices.GetRequiredService<HomePortOptions>().CookieDomain);

    /// <summary>When the caller's current HomePort session ends; a day from now if the request has none.</summary>
    public static async Task<DateTimeOffset> ExpiresAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (CurrentUser.From(http).SessionId is { } sessionId &&
            await http.RequestServices.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
                .Where(s => s.Id == sessionId).Select(s => (DateTime?)s.Expires).FirstOrDefaultAsync(cancellationToken) is { } expires)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc));
        }

        return now + FallbackLifetime;
    }

    public static Task SetAsync(HttpContext http, string name, string value, bool scriptReadable, CancellationToken cancellationToken) =>
        SetAsync(http, name, value, scriptReadable, null, cancellationToken);

    /// <summary>As <see cref="SetAsync(HttpContext, string, string, bool, CancellationToken)"/>, but never longer than <paramref name="maxLifetime"/> from now.</summary>
    public static async Task SetAsync(HttpContext http, string name, string value, bool scriptReadable, TimeSpan? maxLifetime, CancellationToken cancellationToken)
    {
        var expires = await ExpiresAsync(http, cancellationToken);
        if (maxLifetime is { } limit)
        {
            var cap = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow() + limit;
            expires = cap < expires ? cap : expires;
        }

        CompatCookies.Append(http, name, value, expires, scriptReadable);
    }

    public static void Delete(HttpContext http, string name) => CompatCookies.Delete(http, name);

    /// <summary>
    /// Deletes <paramref name="name"/> (on the cookie domain and the host) when the request carries it, once per request
    /// (the cleanup middleware and a sign-in in the same request don't both send the deletion).
    /// </summary>
    public static void DeleteIfPresent(HttpContext http, string name)
    {
        var key = "homeport:sso-deleted:" + name;
        if (http.Request.Cookies.ContainsKey(name) && !http.Items.ContainsKey(key))
        {
            http.Items[key] = true;
            Delete(http, name);
        }
    }

    /// <summary>The browser's address as HomePort sees it (after trusted proxies), for the apps' <c>X-Forwarded-For</c>.</summary>
    public static string? ClientIp(HttpContext http) => Https.EdgeRequests.ForApps(http)?.ToString();
}
