using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>
/// Applies a <see cref="DirectoryGroupDecision"/> to an account, for the directory sign-in and the scheduled directory
/// refresh. Only directory accounts change (<see cref="Manages"/>), never local ones; a group that can't be read changes
/// nothing; the last active Admin is never demoted. Changes are audited through <see cref="AdminAudit.MappedGroup"/>, the
/// one wording every mapped group change uses, so the audit page and the security alerts read them alike.
/// </summary>
internal static partial class DirectoryGroupSync
{
    /// <summary>Which mapping a <c>user.update</c> entry names (<see cref="AdminAudit.MappedGroup"/>: "from directory group mapping").</summary>
    public const string AuditSource = "directory group mapping";

    /// <summary>
    /// A directory account linked under its own user name (<paramref name="subject"/>, its directory link's): one the
    /// directory created or an import made a directory account. Accounts that merely share a name or address with a
    /// directory entry are local accounts and keep their group.
    /// </summary>
    /// <remarks>
    /// The link's subject is the normalized user name cut to the column's length (<see cref="DirectoryIdentity.Subject"/>),
    /// so the account's user name is compared in that same form: a long name would otherwise never match.
    /// </remarks>
    public static bool Manages(User user, string subject) =>
        user.AuthSource == DirectoryIdentity.Provider && PasswordSignIn.IsOwnDirectoryName(user.Username, subject);

    /// <summary>
    /// The existing HomePort group <paramref name="decision"/> gives, or null for "keep the group": a mapped group that
    /// no longer exists falls back to the default group of the mapping, and a default group that no longer exists to null.
    /// </summary>
    public static async Task<int?> TargetAsync(HomePortDb db, DirectoryGroupSettings settings, DirectoryGroupDecision decision, CancellationToken cancellationToken)
    {
        int?[] candidates = decision.Outcome switch
        {
            DirectoryGroupOutcome.Mapped => [decision.GroupId, settings.DefaultGroupId],
            DirectoryGroupOutcome.Default => [decision.GroupId],
            _ => [],
        };
        foreach (var candidate in candidates)
        {
            if (candidate is { } id && await db.Groups.AnyAsync(g => g.Id == id, cancellationToken))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// Moves account <paramref name="userId"/> to the group <paramref name="decision"/> gives, in one serialized write (so
    /// the last-Admin count holds), and audits it. Returns the change, or null when nothing changed. Like the attribute sync
    /// it only applies while the account still has exactly the directory link <paramref name="link"/> the lookup was for
    /// (an admin may remove or move it meanwhile), and, when <paramref name="expectedStamp"/> is given (a sign-in: the
    /// stamp the password was checked under), only while the account's security stamp is still that one, so a password
    /// reset or "sign out everywhere" committed meanwhile is never overridden.
    /// </summary>
    public static async Task<DirectoryGroupChange?> ApplyAsync(
        HomePortDb db, DirectoryGroupSettings settings, int userId, IdentityLink link, string? expectedStamp, DirectoryGroupDecision decision,
        DateTime now, ILogger logger, CancellationToken cancellationToken)
    {
        if (decision.Outcome is not (DirectoryGroupOutcome.Mapped or DirectoryGroupOutcome.Default))
        {
            if (decision.Outcome == DirectoryGroupOutcome.Unreadable)
            {
                LogUnreadable(logger, userId);
            }

            return null;
        }

        var own = db.Database.CurrentTransaction is null;
        await using var transaction = own ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken) : null;
        var user = await db.Users.FindAsync([userId], cancellationToken);
        if (user is null)
        {
            return null;
        }

        await db.Entry(user).ReloadAsync(cancellationToken);
        // Following SHIP may have been turned on while this waited for the directory: the level comes from there then.
        if (await ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken) ||
            !Manages(user, link.Subject) || !await HasLinkAsync(db, user.Id, link, cancellationToken) ||
            (expectedStamp is not null && user.SecurityStamp != expectedStamp) ||
            await TargetAsync(db, settings, decision, cancellationToken) is not { } target || target == user.GroupId)
        {
            return null;
        }

        var from = user.GroupId;
        if (await IsLastActiveAdminAsync(db, user, cancellationToken))
        {
            LogKeptLastAdmin(logger, user.Id, target);
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                UserId = user.Id,
                Username = user.Username,
                Action = "ldap.lastAdminKept",
                Detail = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"The directory group mapping says group {target}, but this is the last active Admin, so they stay Admin. Make another account Admin or map their directory group to Admin."),
            });
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return null;
        }

        user.GroupId = target;
        List<string> changed = [];

        // Admin and Co-Admin passwords are never copied from the directory (auth-and-sso.md §9 item 11), so a copy saved
        // while they were below that must go, or an old directory password would keep working as an Admin with "both".
        // That includes Co-Admin to Admin: a Co-Admin made one by hand may still have the copy from before. A password set
        // on purpose stays; the sessions end either way.
        var promoted = target <= GroupLevels.CoAdmin && target < from && (from > GroupLevels.CoAdmin || user.PasswordHash is not null);
        var cleared = promoted && user.PasswordFromDirectory != false;
        if (cleared)
        {
            ForgetLocalPassword(user);
            changed.Add(PasswordCleared);
        }
        else if (promoted)
        {
            user.RotateSecurityStamp();
        }

        db.AuditLog.Add(AdminAudit.MappedGroup(user, from, target, AuditSource, now, changed));
        await db.SaveChangesAsync(cancellationToken);
        if (promoted)
        {
            await RevokeSessionsAsync(db, user.Id, cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        LogMoved(logger, user.Id, from, target);
        return new DirectoryGroupChange(from, target, user.SecurityStamp, cleared);
    }

    /// <summary>Follows the field list of an entry whose change removed the account's local password copy.</summary>
    public const string PasswordCleared = "local password copy removed";

    /// <summary>The last enabled, unlocked Admin: the mapping never demotes, refuses or locks it out.</summary>
    public static async Task<bool> IsLastActiveAdminAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        user.GroupId == GroupLevels.Admin &&
        !await db.Users.AnyAsync(u => u.Id != user.Id && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked, cancellationToken);

    /// <summary>The account still has exactly this directory link (provider, issuer and subject).</summary>
    private static Task<bool> HasLinkAsync(HomePortDb db, int userId, IdentityLink link, CancellationToken cancellationToken) =>
        db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == link.Provider && l.Issuer == link.Issuer && l.Subject == link.Subject, cancellationToken);

    /// <summary>
    /// The mapping refuses directory account <paramref name="userId"/>'s sign-in. In one serialized write it first checks
    /// the account is the one this directory identity reaches (<paramref name="link"/>, enabled, unlocked) and unchanged
    /// since the password was checked (<paramref name="expectedStamp"/> and <paramref name="expectedHash"/>, read before
    /// the bind; null when unknown). Only then does its local password copy go and its sessions end
    /// (<see cref="DirectoryRefusal.Refused"/>), so neither an old password with "both" nor an open session keeps it in;
    /// otherwise the sign-in is refused and nothing changes (<see cref="DirectoryRefusal.Denied"/>). The last active
    /// Admin is never locked out (<see cref="DirectoryRefusal.LastAdminKept"/>, audited): its sign-in goes on as usual.
    /// </summary>
    /// <param name="otherWayIn">
    /// Only for what's left of a mapping that couldn't be read (<see cref="DirectoryGroupSettings.Unreadable"/>): whether the account has a
    /// way in that works without the directory. Nothing is taken from anybody over such a mapping, and the last active Admin only gets in by
    /// the directory when it's the only way.
    /// </param>
    public static async Task<DirectoryRefusal> RefuseAsync(
        HomePortDb db, int userId, IdentityLink link, string? expectedStamp, string? expectedHash, DateTime now, ILogger logger, CancellationToken cancellationToken,
        Func<Task<bool>>? otherWayIn = null)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        var user = await db.Users.FindAsync([userId], cancellationToken);
        if (user is null)
        {
            return DirectoryRefusal.Denied;
        }

        await db.Entry(user).ReloadAsync(cancellationToken);
        if (await ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken) ||
            !Manages(user, link.Subject) || !await HasLinkAsync(db, user.Id, link, cancellationToken) || user.Disabled || user.Locked ||
            expectedStamp is null || user.SecurityStamp != expectedStamp || user.PasswordHash != expectedHash)
        {
            return DirectoryRefusal.Denied;
        }

        var refused = !await IsLastActiveAdminAsync(db, user, cancellationToken);
        if (otherWayIn is not null && (refused || await otherWayIn()))
        {
            return DirectoryRefusal.Denied;
        }

        if (refused)
        {
            ForgetLocalPassword(user);
        }
        else
        {
            LogKeptLastAdminSignIn(logger, user.Id);
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                UserId = user.Id,
                Username = user.Username,
                Action = "ldap.lastAdminKept",
                Detail = (otherWayIn is null ? "No directory group mapping matches and sign-in needs one to, but" : "The directory group mappings can't be read, but") +
                    " this is the last active Admin, so they may sign in. Make another account Admin or map their directory group to Admin.",
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        if (refused)
        {
            await RevokeSessionsAsync(db, user.Id, cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return refused ? DirectoryRefusal.Refused : DirectoryRefusal.LastAdminKept;
    }

    /// <summary>
    /// For a group change made by hand (the Users page, the users API), inside the caller's write transaction: an account
    /// the directory signs in that moves up to Co-Admin or Admin loses the local copy of its directory password that
    /// sign-ins saved while it was below that, its security stamp changes and its sessions end (sessions don't check the
    /// stamp, so an open one would otherwise carry on with the new rights), as when the mapping promotes it. True when it
    /// did; the caller saves the account and names <see cref="PasswordCleared"/> in its audit entry, after the group change.
    /// Other accounts keep theirs: <c>UserRules.CheckGroupChangeAsync</c> refuses a promotion that would keep a copy.
    /// </summary>
    public static async Task<bool> ForgetPasswordCopyOnPromotionAsync(HomePortDb db, User user, int from, int to, CancellationToken cancellationToken)
    {
        if (to > GroupLevels.CoAdmin || to >= from || user.PasswordHash is null ||
            !await DirectoryPasswordCopy.DirectorySignsInAsync(db, user, cancellationToken))
        {
            return false;
        }

        // A password set on purpose stays; the sessions end all the same.
        var copy = user.PasswordFromDirectory != false;
        if (copy)
        {
            ForgetLocalPassword(user);
        }
        else
        {
            user.RotateSecurityStamp();
        }

        await RevokeSessionsAsync(db, user.Id, cancellationToken);
        return copy;
    }

    /// <summary>
    /// For a single sign-on mapping that promotes an account: its directory password copy goes, its security stamp changes
    /// (pending password sign-ins end; the single sign-on under way carries the new one) and its other sessions end.
    /// <paramref name="keepSessionId"/> (the one being re-checked) stays.
    /// </summary>
    public static async Task ForgetPasswordCopyAtSingleSignOnAsync(HomePortDb db, User user, string? keepSessionId, CancellationToken cancellationToken)
    {
        ForgetLocalPassword(user);
        await db.Sessions.Where(s => s.UserId == user.Id && !s.Revoked && s.Id != keepSessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
    }

    // The tracked account's local copy of a directory password goes and its security stamp changes (two-factor
    // challenges and sign-ins checked under the old one end); RevokeSessionsAsync ends its sessions after the save.
    private static void ForgetLocalPassword(User user)
    {
        user.PasswordHash = null;
        user.PasswordFromDirectory = null;
        user.RotateSecurityStamp();
    }

    // Every session of the account so far. A sign-in that's under way starts its own afterwards, under the new stamp.
    private static async Task RevokeSessionsAsync(HomePortDb db, int userId, CancellationToken cancellationToken)
    {
        await db.Sessions.Where(s => s.UserId == userId && !s.Revoked).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
    }

    [LoggerMessage(EventId = 770, Level = LogLevel.Information, Message = "Directory group mapping moved user {UserId} from group {From} to group {To}")]
    private static partial void LogMoved(ILogger logger, int userId, int from, int to);

    [LoggerMessage(EventId = 771, Level = LogLevel.Warning, Message = "User {UserId} stays Admin although the directory group mapping says group {Group}: they are the last active Admin. Make another account Admin or map their directory group to Admin.")]
    private static partial void LogKeptLastAdmin(ILogger logger, int userId, int group);

    [LoggerMessage(EventId = 776, Level = LogLevel.Warning, Message = "User {UserId} may sign in although no directory group mapping matches: they are the last active Admin. Make another account Admin or map their directory group to Admin.")]
    private static partial void LogKeptLastAdminSignIn(ILogger logger, int userId);

    [LoggerMessage(EventId = 772, Level = LogLevel.Warning, Message = "Couldn't read all directory groups of user {UserId}; their HomePort group stays as it is")]
    private static partial void LogUnreadable(ILogger logger, int userId);
}

/// <summary>A group change the mapping made; <see cref="PasswordCleared"/>: the local password copy went and sessions ended (<see cref="Stamp"/> is the new security stamp).</summary>
internal sealed record DirectoryGroupChange(int From, int To, string Stamp, bool PasswordCleared);
/// <summary>What <see cref="DirectoryGroupSync.RefuseAsync"/> did.</summary>
internal enum DirectoryRefusal
{
    /// <summary>Sign-in refused; the local password copy and the sessions are gone.</summary>
    Refused,

    /// <summary>Sign-in refused; nothing changed (the account isn't verifiably the one this identity reaches, as checked).</summary>
    Denied,

    /// <summary>The last active Admin: not refused.</summary>
    LastAdminKept,
}