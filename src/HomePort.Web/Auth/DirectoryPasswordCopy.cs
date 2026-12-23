using HomePort.Data;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Whether an account's saved password is a copy of its directory password, which with <c>both</c> only stands in while
/// the directory can't be reached (docs/spec/auth-and-sso.md §9 item 20).
/// </summary>
internal static class DirectoryPasswordCopy
{
    // How HomePort audits a password someone set on purpose.
    private static readonly string[] SetActions = ["user.password-reset", "user.password_change", PasswordRecovery.ResetAction, "user.update"];

    /// <summary>
    /// For a hash saved before <see cref="User.PasswordFromDirectory"/> was recorded: a directory account below Co-Admin
    /// has a copy unless something shows it was set on purpose. When something does, that's recorded.
    /// </summary>
    public static async Task<bool> IsAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        if (user.PasswordHash is null)
        {
            return false;
        }

        if (user.PasswordFromDirectory is { } known)
        {
            return known;
        }

        if (user.GroupId <= GroupLevels.CoAdmin ||
            (user.AuthSource != DirectoryIdentity.Provider &&
             !await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken)))
        {
            return false;
        }

        if (!await SetOnPurposeAsync(db, user, cancellationToken))
        {
            return true;
        }

        await RecordSetOnPurposeAsync(db, user, cancellationToken);
        return false;
    }

    /// <summary>Records that the account's current hash was set on purpose, so it stays so once the audit entry that shows it is pruned.</summary>
    public static async Task RecordSetOnPurposeAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var hash = user.PasswordHash;
        await db.Users.Where(u => u.Id == user.Id && u.PasswordHash == hash)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordFromDirectory, false), cancellationToken);
        var property = db.Entry(user).Property(u => u.PasswordFromDirectory);
        property.CurrentValue = property.OriginalValue = false;
        property.IsModified = false;
    }

    // Set by someone after the last directory sign-in, which would have replaced it with the directory password.
    private static async Task<bool> SetOnPurposeAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var named = $"User {user.Id} '";
        var entries = await db.AuditLog.AsNoTracking()
            .Where(e => SetActions.Contains(e.Action) && e.Detail != null && e.Detail.StartsWith(named))
            .Select(e => new { e.Time, e.Action, e.Detail })
            .ToListAsync(cancellationToken);
        var set = entries.Where(e => e.Action != "user.update" || ChangedPassword(e.Detail!)).Max(e => (DateTime?)e.Time);
        if (set is null)
        {
            // Nothing says it was set: only an account HomePort made with a password that never signed in kept its own.
            return user.AuthSource is UserRules.LocalSource or Registration.AuthSource && user.LastLogin is null;
        }

        return !await db.AuditLog.AnyAsync(
            e => e.UserId == user.Id && e.Action == "signin.ok" && e.Time > set && e.Detail != null && e.Detail.StartsWith("method=" + PasswordSignIn.LdapMethod + " "),
            cancellationToken);
    }

    // "User 5 'bob': email, password" lists what changed; "local password copy removed" isn't a password set.
    private static bool ChangedPassword(string detail)
    {
        var list = detail.LastIndexOf("': ", StringComparison.Ordinal);
        return list >= 0 && detail[(list + 3)..].Split(", ").Contains("password");
    }
}
