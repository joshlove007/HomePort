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
    public static async Task<(int From, int To)?> ApplyAsync(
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
        if (from == GroupLevels.Admin &&
            !await db.Users.AnyAsync(u => u.Id != user.Id && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked, cancellationToken))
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
        db.AuditLog.Add(new AuditEntry
        {
            Time = now,
            Action = "user.update",
            Detail = AdminAudit.Describe("User", user.Id, user.Username, [string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {from} to {target}"), AuditReason]),
        });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        LogMoved(logger, user.Id, from, target);
        return (from, target);
    }

    [LoggerMessage(EventId = 770, Level = LogLevel.Information, Message = "Directory group mapping moved user {UserId} from group {From} to group {To}")]
    private static partial void LogMoved(ILogger logger, int userId, int from, int to);

    [LoggerMessage(EventId = 771, Level = LogLevel.Warning, Message = "User {UserId} stays Admin although the directory group mapping says group {Group}: they are the last active Admin. Make another account Admin or map their directory group to Admin.")]
    private static partial void LogKeptLastAdmin(ILogger logger, int userId, int group);

    [LoggerMessage(EventId = 772, Level = LogLevel.Warning, Message = "Couldn't read all directory groups of user {UserId}; their HomePort group stays as it is")]
    private static partial void LogUnreadable(ILogger logger, int userId);
}
