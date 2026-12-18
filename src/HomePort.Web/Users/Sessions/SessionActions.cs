using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// What people can do in the session console, each one checked against the caller as they are now and audited. Run
/// each inside <see cref="AdminWrite.RunAsync"/> so the check and the write are one transaction.
/// </summary>
internal static class SessionActions
{
    /// <summary>Someone ends one of their own other sessions (<c>/account/sessions</c>).</summary>
    public static async Task<(SessionRow? Ended, AdminError? Error)> RevokeOwnAsync(
        HomePortDb db, CurrentUser caller, string? handle, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (await SessionConsole.ResolveOwnerAsync(db, caller, now, cancellationToken) is not { } owner)
        {
            return (null, AdminError.NotAuthorized);
        }

        if (handle == SessionConsole.Handle(caller.SessionId!))
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "Use Sign out to end the session on this device."));
        }

        if (await SessionConsole.RevokeAsync(db, owner.UserId, handle, now, cancellationToken) is not { } ended)
        {
            return (null, new AdminError(StatusCodes.Status404NotFound, "That session has already ended."));
        }

        AdminAudit.Add(db, caller with { Username = owner.Username }, time, "session.revoke", ended.Description);
        await db.SaveChangesAsync(cancellationToken);
        return (ended, null);
    }

    /// <summary>Someone ends all of their sessions but the one they're using. Returns how many ended.</summary>
    public static async Task<(int Count, AdminError? Error)> RevokeOwnOthersAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (await SessionConsole.ResolveOwnerAsync(db, caller, now, cancellationToken) is not { } owner)
        {
            return (0, AdminError.NotAuthorized);
        }

        var count = await SessionConsole.RevokeOthersAsync(db, owner.UserId, caller.SessionId!, now, cancellationToken);
        AdminAudit.Add(db, caller with { Username = owner.Username }, time, "session.revoke-others", $"{count} session(s)");
        await db.SaveChangesAsync(cancellationToken);
        return (count, null);
    }

    /// <summary>
    /// An admin or co-admin ends one of <paramref name="userId"/>'s sessions. <paramref name="caller"/> must already be
    /// re-resolved (<see cref="Components.Admin.AdminPage.ResolveCallerAsync"/>). Their own current session is left to the
    /// user menu's sign-out.
    /// </summary>
    public static async Task<AdminError?> RevokeForUserAsync(
        HomePortDb db, CurrentUser caller, int userId, string handle, TimeProvider time, CancellationToken cancellationToken)
    {
        var (target, error) = await FindRevocableAsync(db, caller, userId, cancellationToken);
        if (target is null)
        {
            return error;
        }

        if (caller.SessionId is { } own && handle == SessionConsole.Handle(own))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Sign out from the user menu to end this session");
        }

        if (await SessionConsole.RevokeAsync(db, target.Id, handle, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } ended)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That session has already ended");
        }

        AdminAudit.Add(db, caller, time, "user.session.revoke", $"{AdminAudit.Describe("User", target.Id, target.Username)}: {ended.Description}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// "Sign out everywhere" on the users page and the sessions view: <see cref="UserRules.RevokeSessionsAsync"/>,
    /// audited as <c>user.signout-all</c>, under the session console's rule for co-admins (<see cref="SessionConsole.CheckCanRevoke"/>).
    /// </summary>
    public static async Task<AdminError?> SignOutEverywhereAsync(HomePortDb db, CurrentUser caller, int userId, TimeProvider time, CancellationToken cancellationToken)
    {
        var (target, error) = await FindRevocableAsync(db, caller, userId, cancellationToken);
        if (target is null)
        {
            return error;
        }

        var count = await UserRules.RevokeSessionsAsync(db, target.Id, time.GetUtcNow().UtcDateTime, cancellationToken);
        AdminAudit.Add(db, caller, time, "user.signout-all", $"{AdminAudit.Describe("User", target.Id, target.Username)}: {count} session(s)");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static async Task<(User? Target, AdminError? Error)> FindRevocableAsync(HomePortDb db, CurrentUser caller, int userId, CancellationToken cancellationToken)
    {
        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (target is null)
        {
            return (null, new AdminError(StatusCodes.Status404NotFound, "User was not found"));
        }

        return SessionConsole.CheckCanRevoke(caller, target) is { } error ? (null, error) : (target, null);
    }
}
