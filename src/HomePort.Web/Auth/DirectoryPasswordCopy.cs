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
    /// For a hash saved before <see cref="User.PasswordFromDirectory"/> was recorded, below Co-Admin: a directory
    /// account's, one that signed in through the directory, or an imported one the directory may know (Organizr copied
    /// directory passwords into it) counts as a copy, unless something shows it was set on purpose. When something does,
    /// that's recorded. <paramref name="directoryMayHaveThem"/> is only asked for an imported account that was never
    /// linked.
    /// </summary>
    public static async Task<bool> IsAsync(
        HomePortDb db, User user, Func<CancellationToken, Task<bool>> directoryMayHaveThem, CancellationToken cancellationToken)
    {
        if (user.PasswordHash is null)
        {
            return false;
        }

        if (user.PasswordFromDirectory is { } known)
        {
            return known;
        }

        if (user.GroupId <= GroupLevels.CoAdmin)
        {
            return false;
        }

        var set = await LastSetAsync(db, user, cancellationToken);
        var viaDirectory = await db.AuditLog
            .Where(e => e.UserId == user.Id && e.Action == "signin.ok" && e.Detail != null && e.Detail.StartsWith("method=" + PasswordSignIn.LdapMethod + " "))
            .MaxAsync(e => (DateTime?)e.Time, cancellationToken);
        if (set is not null && (viaDirectory is null || viaDirectory < set))
        {
            await RecordSetOnPurposeAsync(db, user, cancellationToken);
            return false;
        }

        if (user.AuthSource == DirectoryIdentity.Provider ||
            await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken))
        {
            // Nothing says it was set: only an account HomePort made with a password that never signed in kept its own.
            if (user.AuthSource is UserRules.LocalSource or Registration.AuthSource && user.LastLogin is null)
            {
                await RecordSetOnPurposeAsync(db, user, cancellationToken);
                return false;
            }

            return true;
        }

        return viaDirectory is not null ||
               (user.AuthSource == HomePort.Import.OrganizrImport.ImportedAuthSource && await directoryMayHaveThem(cancellationToken));
    }

    /// <summary>
    /// Whether the directory signs this account in, so a promotion may drop its local password without locking it out.
    /// </summary>
    public static async Task<bool> DirectorySignsInAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        user.AuthSource == DirectoryIdentity.Provider && !user.DirectorySignInDisabled &&
        (await DirectoryAsync(db, cancellationToken)).UsedForSignIn &&
        await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken);

    /// <summary>
    /// Whether the account holds a directory password copy that a promotion would keep, asked without the directory: an
    /// imported account never seen signing in through it counts when a directory is set up.
    /// </summary>
    public static Task<bool> IsKeptOnPromotionAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        IsAsync(db, user, async token => (await DirectoryAsync(db, token)).IsConfigured, cancellationToken);

    private static Task<LdapSettings> DirectoryAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new SettingsStore(db, TimeProvider.System).GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);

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

    // The last time someone set the account's password, since the last import (which rewrites it).
    private static async Task<DateTime?> LastSetAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var imported = await db.AuditLog.Where(e => e.Action == "import.organizr").MaxAsync(e => (DateTime?)e.Time, cancellationToken) ?? DateTime.MinValue;
        var named = $"User {user.Id} '";
        var entries = await db.AuditLog.AsNoTracking()
            .Where(e => SetActions.Contains(e.Action) && e.Time > imported && e.Detail != null && e.Detail.StartsWith(named))
            .Select(e => new { e.Time, e.Action, e.Detail })
            .ToListAsync(cancellationToken);
        return entries.Where(e => e.Action != "user.update" || ChangedPassword(e.Detail!)).Max(e => (DateTime?)e.Time);
    }

    // "User 5 'bob': email, password" lists what changed; "local password copy removed" isn't a password set.
    private static bool ChangedPassword(string detail)
    {
        var list = detail.LastIndexOf("': ", StringComparison.Ordinal);
        return list >= 0 && detail[(list + 3)..].Split(", ").Contains("password");
    }
}
