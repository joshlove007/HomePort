using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// A session as the session console shows it. <see cref="Handle"/> names it in forms instead of its id. <c>Method</c> is
/// the sign-in method in words, <see cref="MethodKey"/> as recorded (<c>oidc:entra</c>), for pages that name providers.
/// </summary>
internal sealed record SessionRow(
    string Handle, DateTime Created, DateTime LastSeen, DateTime Expires, string Network, string Device, string? Method, bool Imported, bool Current,
    string Place = "Unknown network", string Kind = "other", string? MethodKey = null)
{
    public string Description => $"{Device}, {Network}{(Imported ? " (imported from Organizr)" : string.Empty)}";
}

/// <summary>
/// The session console: someone's active sessions, and ending one of them or all but the current one. Used by
/// <c>/account/sessions</c> (people's own sessions) and the admin users page.
/// </summary>
internal static class SessionConsole
{
    /// <summary>
    /// An opaque name for a session that is safe to put in a page: the session id is what the sign-in cookie carries, so
    /// it never leaves the server. Only the owner's own sessions are matched against it.
    /// </summary>
    public static string Handle(string sessionId) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes("homeport-session-handle:" + sessionId)).AsSpan(0, 16));

    /// <summary>At most this many sessions are listed (most recent first); "sign out all other sessions" ends the rest too.</summary>
    public const int MaxListed = 200;

    /// <summary>
    /// The user's sessions that are still valid: <paramref name="currentSessionId"/> first, then the most recently used.
    /// The current session is pinned before the <see cref="MaxListed"/> limit, so it's always listed.
    /// </summary>
    public static async Task<List<SessionRow>> ListAsync(HomePortDb db, int userId, string? currentSessionId, DateTime now, CancellationToken cancellationToken)
    {
        var sessions = await ActiveSessions(db, userId, now)
            .AsNoTracking()
            .OrderByDescending(s => s.Id == currentSessionId)
            .ThenByDescending(s => s.LastSeen)
            .ThenByDescending(s => s.Created)
            .Take(MaxListed)
            .ToListAsync(cancellationToken);
        return [.. sessions.Select(s => ToRow(s, currentSessionId))];
    }

    /// <summary>
    /// Ends the session of <paramref name="userId"/> named by <paramref name="handle"/> and rotates the user's security
    /// stamp, so pending two-factor challenges end too. Returns the ended session, or null when the user has no such
    /// unrevoked session (someone else's handle finds nothing). A session that expired since it was listed is still
    /// revoked and reported as ended, so a later Organizr re-import that extends its expiry can't bring it back. Run
    /// inside a transaction (<see cref="AdminWrite.RunAsync"/>).
    /// </summary>
    public static async Task<SessionRow?> RevokeAsync(HomePortDb db, int userId, string? handle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(handle))
        {
            return null;
        }

        var ids = await db.Sessions.Where(s => s.UserId == userId && !s.Revoked).Select(s => s.Id).ToListAsync(cancellationToken);
        if (ids.FirstOrDefault(id => Handle(id) == handle) is not { } sessionId ||
            await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken) is not { } session)
        {
            return null;
        }

        var ended = await db.Sessions
            .Where(s => s.Id == session.Id && s.UserId == userId && !s.Revoked)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        if (ended == 0)
        {
            return null;
        }

        var stamp = User.NewSecurityStamp();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, stamp), cancellationToken);
        db.AccessChanged();
        return ToRow(session, null);
    }

    /// <summary>Whether the user has a session carried over from Organizr that was never ended, even one that ran out.</summary>
    public static Task<bool> HasImportedAsync(HomePortDb db, int userId, CancellationToken cancellationToken) =>
        db.Sessions.AnyAsync(s => s.UserId == userId && !s.Revoked && s.Id.StartsWith(OrganizrImport.ImportedSessionPrefix), cancellationToken);

    /// <summary>Ends every session of the user but <paramref name="keepSessionId"/> ("sign out all other sessions").</summary>
    public static Task<int> RevokeOthersAsync(HomePortDb db, int userId, string keepSessionId, DateTime now, CancellationToken cancellationToken) =>
        UserRules.RevokeSessionsAsync(db, userId, now, cancellationToken, keepSessionId);

    /// <summary>
    /// Who may end another person's sessions from the admin pages: an Admin anyone's; a Co-Admin only those of people
    /// below Co-Admin, not an Admin's, another Co-Admin's or their own (their own are on <c>/account/sessions</c>). Both
    /// may look.
    /// </summary>
    public static AdminError? CheckCanRevoke(CurrentUser caller, User target) =>
        caller.GroupId == GroupLevels.Admin || (caller.GroupId == GroupLevels.CoAdmin && target.GroupId > GroupLevels.CoAdmin)
            ? null
            : new AdminError(StatusCodes.Status401Unauthorized, "Only an admin can sign out admins and co-admins");

    /// <summary>
    /// The caller as they are in the database now, for their own account page: null unless the session they sent is
    /// still active and still theirs (not revoked or expired, account not locked or disabled).
    /// </summary>
    public static async Task<Sessions.ActiveSession?> ResolveOwnerAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken) =>
        caller is { Id: { } id, SessionId: { } sessionId } &&
        await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is { } active &&
        active.UserId == id
            ? active
            : null;

    /// <summary>Signed-in hook: notes how the session that just started was signed in.</summary>
    public static async Task RecordMethodAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        if (CurrentUser.From(signIn.Http).SessionId is not { } sessionId || string.IsNullOrEmpty(signIn.Method))
        {
            return;
        }

        var method = signIn.Method.Length > 50 ? signIn.Method[..50] : signIn.Method;
        var db = signIn.Http.RequestServices.GetRequiredService<HomePortDb>();
        await db.Sessions
            .Where(s => s.Id == sessionId && s.UserId == signIn.User.Id && s.Method == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, method), cancellationToken);
    }

    private static IQueryable<Session> ActiveSessions(HomePortDb db, int userId, DateTime now) =>
        db.Sessions.Where(s => s.UserId == userId && !s.Revoked && s.Expires > now);

    private static SessionRow ToRow(Session session, string? currentSessionId) =>
        new(
            Handle(session.Id),
            session.Created,
            session.LastSeen,
            session.Expires,
            SessionDisplay.Network(session.IpAddress),
            SessionDisplay.Device(session.UserAgent),
            SessionDisplay.Method(session.Method),
            SessionDisplay.IsImported(session.Id),
            session.Id == currentSessionId,
            SessionDisplay.Place(session.IpAddress),
            SessionDisplay.Kind(session.UserAgent),
            session.Method);
}
