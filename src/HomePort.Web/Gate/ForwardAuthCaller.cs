using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Gate;

/// <summary>
/// Who is asking, for forward auth: the HomePort session cookie, else the Organizr-compatible cookie, else a guest
/// (the same order and validity rules as every other request, see <see cref="CompatAuthenticationHandler"/>), with
/// valid sessions remembered for a few seconds in <see cref="ForwardAuthCache"/>. It never writes a cookie.
/// </summary>
internal static class ForwardAuthCaller
{
    /// <summary>
    /// The caller. With <paramref name="allowApiKey"/> (the compat routes) the install API key counts as level 0, like
    /// <see cref="CompatCaller"/>: that user at level 0 with a session, else the <c>Organizr API</c> caller.
    /// </summary>
    public static Task<ForwardAuthIdentity> ResolveAsync(HttpContext http, bool allowApiKey, CancellationToken cancellationToken) =>
        ResolveAsync(http, allowApiKey, allowCompatCookie: true, cancellationToken);

    /// <summary>
    /// <see cref="ResolveAsync(HttpContext, bool, CancellationToken)"/>, optionally ignoring the Organizr-compatible cookie
    /// (SameSite=None, so another site's page can make the browser send it; the built-in gate ignores it on such requests).
    /// </summary>
    public static async Task<ForwardAuthIdentity> ResolveAsync(HttpContext http, bool allowApiKey, bool allowCompatCookie, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var cache = services.GetRequiredService<ForwardAuthCache>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        var identity = await FromSessionCookieAsync(http, now, cancellationToken) ??
                       (allowCompatCookie ? await FromCompatCookieAsync(http, cache, now, cancellationToken) : null);

        if (allowApiKey)
        {
            await CompatSession.ResolveApiKeyAsync(http, cancellationToken);
            if (CompatSession.IsApiKey(http))
            {
                if (ApiTokens.ApiTokenAuth.Covering(http) is { } token)
                {
                    return new ForwardAuthIdentity(null, token.Username, null, GroupLevels.Admin, null);
                }

                return identity is { UserId: not null }
                    ? identity with { GroupId = GroupLevels.Admin }
                    : new ForwardAuthIdentity(null, CompatCaller.ApiKeyUsername, null, GroupLevels.Admin, null);
            }
        }

        return identity ?? ForwardAuthIdentity.Guest;
    }

    private static async Task<ForwardAuthIdentity?> FromSessionCookieAsync(HttpContext http, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Read the ticket the way the cookie handler does, but without its side effects (renewing or deleting the cookie).
        var options = http.RequestServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthSetup.Scheme);
        var value = options.CookieManager.GetRequestCookie(http, options.Cookie.Name!);
        if (string.IsNullOrEmpty(value) ||
            options.TicketDataFormat.Unprotect(value) is not { } ticket ||
            !SessionCookie.Accepts(http, ticket.Properties) ||
            ticket.Properties.ExpiresUtc is { } expires && expires <= now ||
            ticket.Principal.FindFirstValue(HomePortClaims.SessionId) is not { Length: > 0 } sessionId)
        {
            return null;
        }

        return await FromSessionIdAsync(http, sessionId, ticket.Properties.ExpiresUtc, cancellationToken);
    }

    /// <summary>
    /// The identity behind an active HomePort session, or null when it's revoked, expired or its user blocked. Cached
    /// like the cookie checks (and dropped by <see cref="AccessGeneration"/>), never past <paramref name="notAfter"/>.
    /// The built-in gate's host cookie names its session this way.
    /// </summary>
    internal static async Task<ForwardAuthIdentity?> FromSessionIdAsync(HttpContext http, string sessionId, DateTimeOffset? notAfter, CancellationToken cancellationToken)
    {
        var cache = http.RequestServices.GetRequiredService<ForwardAuthCache>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (notAfter is { } end && end <= now)
        {
            return null;
        }

        var key = "session:" + sessionId;
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        // Taken before reading, so a change saved meanwhile makes this entry stale at once.
        var generation = await GenerationAsync(http, cache, db);
        if (cache.TryGet(key, generation, out var cached))
        {
            return cached;
        }

        if (await Sessions.FindActiveAsync(db, sessionId, now.UtcDateTime, cancellationToken) is not { } active)
        {
            return null;
        }

        Sessions.Touch(http.RequestServices, sessionId, active, now.UtcDateTime);
        var identity = await LoadAsync(db, active, sessionId, cancellationToken);
        cache.Add(key, identity, generation, Earliest(SessionEnd(active), notAfter));
        return identity;
    }

    private static async Task<ForwardAuthIdentity?> FromCompatCookieAsync(HttpContext http, ForwardAuthCache cache, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cookies = http.Request.Cookies;
        if (!cookies.Keys.Any(name => name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)))
        {
            return null;
        }

        var keys = http.RequestServices.GetRequiredService<CompatKeys>();
        var name = await cache.CookieNameAsync(() => keys.GetCookieNameAsync(cancellationToken));
        if (!cookies.TryGetValue(name, out var token) || string.IsNullOrEmpty(token))
        {
            return null;
        }

        // The answer can depend on the browser and address (matchUserAgent / matchUserIP), and on where HomePort is
        // and which side was asked (SessionCookie.PlainCounts), so they're part of the key.
        var address = http.RequestServices.GetRequiredService<Hosting.HomePortOptions>().Address;
        var key = "compat:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{token}\n{http.Request.Headers.UserAgent}\n{http.Connection.RemoteIpAddress}\n{address.HttpsForGood}\n{address.PublicUrl}\n{SessionCookie.UsesSecureName(http)}")));
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        // Taken before reading, so a change saved meanwhile makes this entry stale at once.
        var generation = await GenerationAsync(http, cache, db);
        if (cache.TryGet(key, generation, out var cached))
        {
            return cached;
        }

        var check = await CompatSession.CheckAsync(http, token, cancellationToken);
        if (check is not { State: CompatSession.TokenState.Valid, Session: { } active, Claims: { } claims, SessionId: { } sessionId })
        {
            return ForwardAuthIdentity.Guest with { StaleCookie = true };
        }

        Sessions.Touch(http.RequestServices, sessionId, active, now.UtcDateTime);
        var identity = await LoadAsync(db, active, sessionId, cancellationToken);
        cache.Add(key, identity, generation, Earliest(SessionEnd(active), claims.Expires));
        return identity;
    }

    // A cached answer never outlives the session or the cookie's own expiry.
    private static DateTimeOffset SessionEnd(Sessions.ActiveSession active) => new(DateTime.SpecifyKind(active.Expires, DateTimeKind.Utc));

    // The shared stamp's read may be shared with other requests waiting for it, so it doesn't stop with this one.
    private static Task<ForwardAuthGeneration> GenerationAsync(HttpContext http, ForwardAuthCache cache, HomePortDb db) =>
        cache.GenerationAsync(
            http.RequestServices.GetRequiredService<DatabaseVersion>().Read(db),
            () => SharedAccessStamp.ReadSharedAsync(db, CancellationToken.None));

    private static DateTimeOffset Earliest(DateTimeOffset session, DateTimeOffset? cookie) =>
        cookie is { } value && value < session ? value : session;

    private static async Task<ForwardAuthIdentity> LoadAsync(HomePortDb db, Sessions.ActiveSession active, string? sessionId, CancellationToken cancellationToken)
    {
        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == active.UserId)
            .Select(u => new { u.Email, u.DisplayName, GroupName = db.Groups.Where(g => g.Id == u.GroupId).Select(g => g.Name).FirstOrDefault() })
            .FirstOrDefaultAsync(cancellationToken);
        return new ForwardAuthIdentity(active.UserId, active.Username, row?.Email, active.GroupId, row?.GroupName) { SessionId = sessionId, DisplayName = row?.DisplayName };
    }
}
