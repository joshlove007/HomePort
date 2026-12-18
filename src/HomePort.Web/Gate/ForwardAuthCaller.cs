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
    public static async Task<ForwardAuthIdentity> ResolveAsync(HttpContext http, bool allowApiKey, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var cache = services.GetRequiredService<ForwardAuthCache>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

        var identity = await FromSessionCookieAsync(http, cache, now, cancellationToken) ??
                       await FromCompatCookieAsync(http, cache, now, cancellationToken);

        if (allowApiKey)
        {
            await CompatSession.ResolveApiKeyAsync(http, cancellationToken);
            if (CompatSession.IsApiKey(http))
            {
                return identity is { UserId: not null }
                    ? identity with { GroupId = GroupLevels.Admin }
                    : new ForwardAuthIdentity(null, CompatCaller.ApiKeyUsername, null, GroupLevels.Admin, null);
            }
        }

        return identity ?? ForwardAuthIdentity.Guest;
    }

    private static async Task<ForwardAuthIdentity?> FromSessionCookieAsync(HttpContext http, ForwardAuthCache cache, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Read the ticket the way the cookie handler does, but without its side effects (renewing or deleting the cookie).
        var options = http.RequestServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthSetup.Scheme);
        var value = options.CookieManager.GetRequestCookie(http, options.Cookie.Name!);
        if (string.IsNullOrEmpty(value) ||
            options.TicketDataFormat.Unprotect(value) is not { } ticket ||
            ticket.Properties.ExpiresUtc is { } expires && expires <= now ||
            ticket.Principal.FindFirstValue(HomePortClaims.SessionId) is not { Length: > 0 } sessionId)
        {
            return null;
        }

        var key = "session:" + sessionId;
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        // Taken before reading, so a change saved meanwhile makes this entry stale at once.
        var generation = await cache.GenerationAsync(() => AccessGeneration.ReadSharedAsync(db, cancellationToken));
        if (cache.TryGet(key, generation, out var cached))
        {
            return cached;
        }

        if (await Sessions.FindActiveAsync(db, sessionId, now.UtcDateTime, cancellationToken) is not { } active)
        {
            return null;
        }

        await Sessions.TouchAsync(db, sessionId, active, now.UtcDateTime, cancellationToken);
        var identity = await LoadAsync(db, active, cancellationToken);
        cache.Add(key, identity, generation, Earliest(SessionEnd(active), ticket.Properties.ExpiresUtc));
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

        // The answer can depend on the browser and address (matchUserAgent / matchUserIP), so they're part of the key.
        var key = "compat:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{token}\n{http.Request.Headers.UserAgent}\n{http.Connection.RemoteIpAddress}")));
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        // Taken before reading, so a change saved meanwhile makes this entry stale at once.
        var generation = await cache.GenerationAsync(() => AccessGeneration.ReadSharedAsync(db, cancellationToken));
        if (cache.TryGet(key, generation, out var cached))
        {
            return cached;
        }

        var check = await CompatSession.CheckAsync(http, token, cancellationToken);
        if (check is not { State: CompatSession.TokenState.Valid, Session: { } active, Claims: { } claims, SessionId: { } sessionId })
        {
            return ForwardAuthIdentity.Guest with { StaleCookie = true };
        }

        await Sessions.TouchAsync(db, sessionId, active, now.UtcDateTime, cancellationToken);
        var identity = await LoadAsync(db, active, cancellationToken);
        cache.Add(key, identity, generation, Earliest(SessionEnd(active), claims.Expires));
        return identity;
    }

    // A cached answer never outlives the session or the cookie's own expiry.
    private static DateTimeOffset SessionEnd(Sessions.ActiveSession active) => new(DateTime.SpecifyKind(active.Expires, DateTimeKind.Utc));

    private static DateTimeOffset Earliest(DateTimeOffset session, DateTimeOffset? cookie) =>
        cookie is { } value && value < session ? value : session;

    private static async Task<ForwardAuthIdentity> LoadAsync(HomePortDb db, Sessions.ActiveSession active, CancellationToken cancellationToken)
    {
        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == active.UserId)
            .Select(u => new { u.Email, GroupName = db.Groups.Where(g => g.Id == u.GroupId).Select(g => g.Name).FirstOrDefault() })
            .FirstOrDefaultAsync(cancellationToken);
        return new ForwardAuthIdentity(active.UserId, active.Username, row?.Email, active.GroupId, row?.GroupName);
    }
}
