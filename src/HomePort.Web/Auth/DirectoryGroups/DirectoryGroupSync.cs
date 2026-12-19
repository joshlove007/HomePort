using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>
/// Applies a <see cref="DirectoryGroupDecision"/> to an account, for the directory sign-in and the scheduled directory
/// refresh. Only directory accounts change (<see cref="Manages"/>), never local ones; a group that can't be read changes
/// nothing; the last active Admin is never demoted. Changes are audited as <c>user.update</c> with the same
/// <c>group 4 to 0</c> wording as every other group change, so the audit page and the security alerts read them alike.
/// </summary>
internal static partial class DirectoryGroupSync
{
    /// <summary>Follows the field list of a mapping's <c>user.update</c> entry.</summary>
    public const string AuditReason = "by the directory group mapping";

    /// <summary>
    /// A directory account linked under its own user name (<paramref name="subject"/>, its directory link's): one the
    /// directory created or an import made a directory account. Accounts that merely share a name or address with a
    /// directory entry are local accounts and keep their group.
    /// </summary>
    public static bool Manages(User user, string subject) =>
        user.AuthSource == DirectoryIdentity.Provider && PasswordSignIn.SameUsername(user.Username, subject);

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
    /// the last-Admin count holds), and audits it. Returns the change, or null when nothing changed.
    /// </summary>
    public static async Task<DirectoryGroupChange?> ApplyAsync(
        HomePortDb db, DirectoryGroupSettings settings, int userId, string subject, DirectoryGroupDecision decision, DateTime now, ILogger logger, CancellationToken cancellationToken)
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
        if (!Manages(user, subject) || await TargetAsync(db, settings, decision, cancellationToken) is not { } target || target == user.GroupId)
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
        List<string> changed = [string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {from} to {target}")];

        // Admin and Co-Admin passwords are never copied from the directory (auth-and-sso.md §9 item 11), so a copy saved
        // while they were below that must go, or an old directory password would keep working as an Admin with "both".
        // Moves between Co-Admin and Admin keep theirs: no directory copy is ever saved there.
        var cleared = target <= GroupLevels.CoAdmin && from > GroupLevels.CoAdmin;
        if (cleared)
        {
            ForgetLocalPassword(user);
            changed.Add(PasswordCleared);
        }

        changed.Add(AuditReason);
        db.AuditLog.Add(new AuditEntry
        {
            Time = now,
            Action = "user.update",
            Detail = AdminAudit.Describe("User", user.Id, user.Username, changed),
        });
        await db.SaveChangesAsync(cancellationToken);
        if (cleared)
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

    /// <summary>
    /// The mapping refuses directory account <paramref name="userId"/>: in one serialized write its local password copy
    /// goes and its sessions end, so neither an old password with "both" nor an open session keeps it in. Returns false
    /// (and audits that) when it's the last active Admin, which the mapping never locks out; then sign-in goes on as usual.
    /// </summary>
    public static async Task<bool> RefuseAsync(HomePortDb db, int userId, string subject, DateTime now, ILogger logger, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        var user = await db.Users.FindAsync([userId], cancellationToken);
        if (user is null)
        {
            return true;
        }

        await db.Entry(user).ReloadAsync(cancellationToken);
        if (!Manages(user, subject))
        {
            return true;
        }

        var refused = !await IsLastActiveAdminAsync(db, user, cancellationToken);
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
                Detail = "No directory group mapping matches and sign-in needs one to, but this is the last active Admin, so they may sign in. Make another account Admin or map their directory group to Admin.",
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

        return refused;
    }

    // The tracked account's local copy of a directory password goes and its security stamp changes (two-factor
    // challenges and sign-ins checked under the old one end); RevokeSessionsAsync ends its sessions after the save.
    private static void ForgetLocalPassword(User user)
    {
        user.PasswordHash = null;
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