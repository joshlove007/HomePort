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
        http.Items.TryGetValue(Item, out var value) && value is Noted noted ? noted.SessionId : null;

    /// <summary>
    /// For a locked session an imported Organizr token named: the group the token was issued for, which the account must
    /// still be in for the unlock (<see cref="CompatSession.CheckAsync"/> revokes such a token once the group changed).
    /// </summary>
    public static int? LockedIssuedGroupId(HttpContext http) =>
        http.Items.TryGetValue(Item, out var value) && value is Noted noted ? noted.IssuedGroupId : null;

    /// <summary>
    /// Records <paramref name="sessionId"/> as this request's locked session (<see cref="LockedSessionId"/>), with the
    /// group an imported Organizr token was issued for when that's what named it.
    /// </summary>
    internal static void Note(HttpContext http, string sessionId, int? issuedGroupId = null) => http.Items[Item] = new Noted(sessionId, issuedGroupId);

    /// <summary>
    /// Locks or unlocks one of <paramref name="userId"/>'s live sessions. False when there's no such session, the account
    /// is blocked or disabled, or (when given) its security stamp is no longer <paramref name="stamp"/> or its group no
    /// longer <paramref name="issuedGroupId"/>; in that last case the session is revoked, as its token would be.
    /// </summary>
    public static async Task<bool> SetAsync(
        HomePortDb db, string sessionId, int userId, bool locked, DateTime now, CancellationToken cancellationToken, string? stamp = null, int? issuedGroupId = null)
    {
        var changed = await db.Sessions
            // The account's block and disabled flags (and for an unlock the stamp the password was checked under, and an
            // imported token's group) are part of the update, so an account blocked, reset, re-synced from the directory
            // or moved to another group after the check can't unlock (blocking ends the sessions there are, and one may be saved just after).
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && s.Expires > now && !s.User!.Locked && !s.User.Disabled &&
                        (stamp == null || s.User.SecurityStamp == stamp) &&
                        (issuedGroupId == null || s.User.GroupId == issuedGroupId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, locked), cancellationToken);
        if (changed == 0 && issuedGroupId is not null)
        {
            await db.Sessions.Where(s => s.Id == sessionId && s.User!.GroupId != issuedGroupId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        }

        // Forward auth keeps sessions for a few seconds; this makes it look again.
        db.AccessChanged();
        return changed == 1;
    }

    private sealed record Noted(string SessionId, int? IssuedGroupId);
}
