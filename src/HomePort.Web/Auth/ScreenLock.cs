using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Organizr's lock screen, per session (<see cref="Session.ScreenLocked"/>): a locked session is refused everywhere
/// (<see cref="Sessions.FindActiveAsync"/> doesn't find it, so pages, the API, forward auth and open admin pages all
/// treat the browser as signed out), but its cookies stay so the account's password can unlock it again
/// (<c>POST /api/v2/users/unlock</c>). Signing in again starts a new session and ends the locked one; signing out ends it too.
/// </summary>
internal static class ScreenLock
{
    private const string Item = "homeport:screen-locked-session";

    /// <summary>The locked session this request's cookie named, if any (the caller itself is a guest).</summary>
    public static string? LockedSessionId(HttpContext http) =>
        http.Items.TryGetValue(Item, out var value) ? value as string : null;

    /// <summary>
    /// While authenticating: when <paramref name="sessionId"/> is a session behind the lock screen (and otherwise usable,
    /// of <paramref name="userId"/> when given), notes it for <see cref="LockedSessionId"/> and returns true.
    /// </summary>
    internal static async Task<bool> NoteIfLockedAsync(HttpContext http, string? sessionId, int? userId, DateTime now, CancellationToken cancellationToken)
    {
        if (sessionId is null || !await IsLockedAsync(http.RequestServices.GetRequiredService<HomePortDb>(), sessionId, userId, now, cancellationToken))
        {
            return false;
        }

        Note(http, sessionId);
        return true;
    }

    /// <summary>Whether <paramref name="sessionId"/> is a session behind the lock screen, otherwise usable (of <paramref name="userId"/> when given).</summary>
    internal static Task<bool> IsLockedAsync(HomePortDb db, string sessionId, int? userId, DateTime now, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking().AnyAsync(
            s => s.Id == sessionId && s.ScreenLocked && !s.Revoked && s.Expires > now && !s.User!.Locked && !s.User.Disabled &&
                 (userId == null || s.UserId == userId),
            cancellationToken);

    /// <summary>Records <paramref name="sessionId"/> as this request's locked session (<see cref="LockedSessionId"/>).</summary>
    internal static void Note(HttpContext http, string sessionId) => http.Items[Item] = sessionId;

    /// <summary>
    /// Locks or unlocks one of <paramref name="userId"/>'s live sessions. False when there's no such session, the account
    /// is blocked or disabled, or (when given) its security stamp is no longer <paramref name="stamp"/>.
    /// </summary>
    public static async Task<bool> SetAsync(HomePortDb db, string sessionId, int userId, bool locked, DateTime now, CancellationToken cancellationToken, string? stamp = null)
    {
        var changed = await db.Sessions
            // The account's block and disabled flags (and for an unlock the stamp the password was checked under) are part
            // of the update, so an account blocked, reset or re-synced from the directory after the check can't unlock
            // (blocking doesn't revoke sessions).
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && s.Expires > now && !s.User!.Locked && !s.User.Disabled &&
                        (stamp == null || s.User.SecurityStamp == stamp))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, locked), cancellationToken);
        // Forward auth keeps sessions for a few seconds; this makes it look again.
        db.AccessChanged();
        return changed == 1;
    }
}
