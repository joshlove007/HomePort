using System.Buffers.Text;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using HomePort.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Server-side sessions behind the HomePort cookie. The cookie names a <see cref="Session"/> row; every request checks
/// that row and reads the user's current group from the database, so revocation and group changes apply at once.
/// </summary>
internal static class Sessions
{
    /// <summary>
    /// Records a new session for <paramref name="user"/> and issues the cookie. Sign-in flows call this after checking
    /// credentials, then <see cref="SignInHooks.RunSignedInAsync"/>.
    /// </summary>
    public static async Task<Session> StartAsync(HttpContext context, User user, TimeSpan lifetime)
    {
        var db = context.RequestServices.GetRequiredService<HomePortDb>();
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var userAgent = context.Request.Headers.UserAgent.ToString();
        var session = new Session
        {
            Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)),
            UserId = user.Id,
            Created = now,
            Expires = now + lifetime,
            LastSeen = now,
            IpAddress = context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = userAgent.Length > 500 ? userAgent[..500] : userAgent,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(context.RequestAborted);

        // Signing in again from behind the lock screen replaces the locked session.
        if (ScreenLock.LockedSessionId(context) is { } locked)
        {
            await db.Sessions.Where(s => s.Id == locked).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), context.RequestAborted);
            db.AccessChanged();
        }

        var principal = CreatePrincipal(user.Id, user.Username, user.GroupId, session.Id);
        await context.SignInAsync(
            AuthSetup.Scheme,
            principal,
            new AuthenticationProperties { IsPersistent = true });

        // The rest of this request (the signed-in hooks) sees the new session.
        context.User = principal;
        return session;
    }

    /// <summary>Runs the signing-out hooks (<see cref="SignInHooks"/>), then revokes the caller's session and clears the cookie.</summary>
    public static async Task EndAsync(HttpContext context)
    {
        var caller = CurrentUser.From(context);
        var db = context.RequestServices.GetRequiredService<HomePortDb>();
        var user = caller.Id is { } id ? await db.Users.FindAsync([id], context.RequestAborted) : null;
        await context.RequestServices.GetRequiredService<SignInHooks>().RunSigningOutAsync(context, user, context.RequestAborted);

        // Signing out from behind the lock screen ends the locked session.
        if ((caller.SessionId ?? ScreenLock.LockedSessionId(context)) is { } sessionId)
        {
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), context.RequestAborted);
            db.AccessChanged();
        }

        await context.SignOutAsync(AuthSetup.Scheme);
    }

    /// <summary>Cookie validation hook: rejects revoked, expired, locked or disabled sessions and refreshes the group.</summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var sessionId = context.Principal?.FindFirstValue(HomePortClaims.SessionId);
        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        var active = sessionId is null ? null : await FindActiveAsync(db, sessionId, now, context.HttpContext.RequestAborted);
        if (active is null)
        {
            context.RejectPrincipal();
            // A locked screen keeps its cookie, so the password can unlock it again.
            if (sessionId is null || !await ScreenLock.NoteIfLockedAsync(context.HttpContext, sessionId, null, now, context.HttpContext.RequestAborted))
            {
                await context.HttpContext.SignOutAsync(AuthSetup.Scheme);
            }

            return;
        }

        context.ReplacePrincipal(CreatePrincipal(active.UserId, active.Username, active.GroupId, sessionId!));
        Touch(services, sessionId!, active, now);
    }

    /// <summary>Notes that the session was just used (<see cref="SessionTouches"/> writes it later; this never waits).</summary>
    internal static void Touch(IServiceProvider services, string sessionId, ActiveSession active, DateTime now) =>
        services.GetRequiredService<SessionTouches>().Touch(sessionId, active.LastSeen, now);

    /// <summary>
    /// The session and its user's current group, or null when it's revoked, expired, unknown, behind the lock screen
    /// (<see cref="ScreenLock"/>), or the user is locked or disabled.
    /// </summary>
    internal static async Task<ActiveSession?> FindActiveAsync(HomePortDb db, string sessionId, DateTime now, CancellationToken cancellationToken)
    {
        var row = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.UserId, s.Revoked, s.ScreenLocked, s.Expires, s.LastSeen, s.User!.Username, s.User.GroupId, s.User.Locked, s.User.Disabled })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null || row.Revoked || row.ScreenLocked || row.Expires <= now || row.Locked || row.Disabled
            ? null
            : new ActiveSession(row.UserId, row.Username, row.GroupId, row.LastSeen, row.Expires);
    }

    internal sealed record ActiveSession(int UserId, string Username, int GroupId, DateTime LastSeen, DateTime Expires);

    internal static ClaimsPrincipal CreatePrincipal(int userId, string username, int groupId, string sessionId) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, username),
                new Claim(HomePortClaims.UserId, userId.ToString(CultureInfo.InvariantCulture)),
                new Claim(HomePortClaims.GroupId, groupId.ToString(CultureInfo.InvariantCulture)),
                new Claim(HomePortClaims.SessionId, sessionId),
            ],
            AuthSetup.Scheme));
}
