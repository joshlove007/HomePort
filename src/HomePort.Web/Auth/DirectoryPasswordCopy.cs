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
    /// that's recorded. <paramref name="directoryHasThem"/> is only asked for an imported account that was never linked:
    /// true (it's there, which is recorded), false (it isn't) or null (can't tell, so it counts for now).
    /// </summary>
    public static async Task<bool> IsAsync(
        HomePortDb db, User user, Func<CancellationToken, Task<bool?>> directoryHasThem, CancellationToken cancellationToken)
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
        var linked = await IsDirectoryAccountAsync(db, user, cancellationToken);
        // Make local changes the account's origin, but not the record that it was imported.
        var imported = user.AuthSource == HomePort.Import.OrganizrImport.ImportedAuthSource ||
            await db.ExternalLogins.AnyAsync(
                l => l.UserId == user.Id && l.Provider == HomePort.Import.OrganizrImport.ImportProvenanceProvider, cancellationToken);
        var formerlyLinked = !linked && await WasUnlinkedAsync(db, user, cancellationToken);
        // Before this was recorded, a directory sign-in saved its copy before the two-factor step, so one abandoned there
        // overwrote the password without an entry: with two-factor sign-in in play, what was set before can't be trusted.
        // An imported or since unlinked account may have been linked then.
        var unseen = (linked || imported || formerlyLinked) && await HadTwoFactorAsync(db, user, set ?? DateTime.MinValue, cancellationToken);
        if (!unseen && set is not null && (viaDirectory is null || viaDirectory < set))
        {
            await RecordAsync(db, user, fromDirectory: false, cancellationToken);
            return false;
        }

        if (linked || (formerlyLinked && unseen))
        {
            // Nothing says it was set: only an account HomePort made with a password that never signed in kept its own.
            if (!unseen && user.AuthSource is UserRules.LocalSource or Registration.AuthSource && user.LastLogin is null)
            {
                await RecordAsync(db, user, fromDirectory: false, cancellationToken);
                return false;
            }

            await RecordAsync(db, user, fromDirectory: true, cancellationToken);
            return true;
        }

        if (viaDirectory is not null)
        {
            // Recorded, so it's still known once the sign-in entry is pruned.
            await RecordAsync(db, user, fromDirectory: true, cancellationToken);
            return true;
        }

        if (!imported)
        {
            return false;
        }

        var found = await directoryHasThem(cancellationToken);
        if (found == true)
        {
            // Kept, so it still counts once the directory account is gone.
            await RecordAsync(db, user, fromDirectory: true, cancellationToken);
        }

        return found != false;
    }

    // Only the list after the name says what was removed; the name may hold "ldap" itself.
    private static async Task<bool> WasUnlinkedAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var named = $"User {user.Id} '";
        var entries = await db.AuditLog.AsNoTracking()
            .Where(e => (e.Action == "user.directory-unlink" || e.Action == "user.links-removed") && e.Detail != null && e.Detail.StartsWith(named))
            .Select(e => new { e.Action, e.Detail })
            .ToListAsync(cancellationToken);
        return entries.Any(e => e.Action == "user.directory-unlink" || Listed(e.Detail!).Contains(DirectoryIdentity.Provider));
    }

    // What follows the quoted name: "a, b", or nothing when the entry ends with the name (which may itself hold "': ").
    private static string[] Listed(string detail)
    {
        var list = detail.LastIndexOf("': ", StringComparison.Ordinal);
        return list >= 0 && !detail.EndsWith('\'') ? detail[(list + 3)..].Split(", ") : [];
    }

    private static async Task<bool> HadTwoFactorAsync(HomePortDb db, User user, DateTime since, CancellationToken cancellationToken)
    {
        var secret = PasswordSignIn.TotpSecretName(user.Id);
        var named = $"User {user.Id} '";
        // An Admin's reset names the account only in its text; its UserId is the Admin's.
        var reset = $"two-factor sign-in turned off for user {user.Id}";
        return await db.Secrets.AnyAsync(s => s.Name == secret, cancellationToken) ||
            await db.AuditLog.AnyAsync(
                e => e.Time > since &&
                    ((e.Action == "user.2fa.reset" && e.Detail == reset) ||
                     (e.Action == "user.2fa.off" && (e.UserId == user.Id || (e.Detail != null && e.Detail.StartsWith(named))))),
                cancellationToken);
    }

    /// <summary>
    /// Before an account is linked to the directory for the first time: a password it already has that isn't a copy is
    /// recorded as set on purpose, since a link made now says nothing about where it came from.
    /// </summary>
    public static async Task ClassifyBeforeLinkAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        if (user.PasswordHash is not null && user.PasswordFromDirectory is null && user.GroupId > GroupLevels.CoAdmin &&
            !await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken) &&
            !await IsAsync(db, user, _ => Task.FromResult<bool?>(null), cancellationToken))
        {
            await RecordAsync(db, user, fromDirectory: false, cancellationToken);
        }
    }

    /// <summary>
    /// Records, once at startup, what can be told now about every hash from before this was recorded, while the audit
    /// entries that show it are still there.
    /// </summary>
    public static async Task RecordAllAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var unknown = await db.Users.Where(u => u.PasswordHash != null && u.PasswordFromDirectory == null && u.GroupId > GroupLevels.CoAdmin)
            .ToListAsync(cancellationToken);
        foreach (var user in unknown)
        {
            // An imported account the directory was never asked about stays unknown.
            await IsAsync(db, user, _ => Task.FromResult<bool?>(false), cancellationToken);
        }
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
    public static async Task<bool> IsKeptOnPromotionAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        // A directory Co-Admin's password of unknown origin may be a copy saved before they became one.
        if (user is { GroupId: <= GroupLevels.CoAdmin, PasswordHash: not null, PasswordFromDirectory: null } &&
            await IsDirectoryAccountAsync(db, user, cancellationToken))
        {
            return true;
        }

        return await IsAsync(db, user, async token => (await DirectoryAsync(db, token)).IsConfigured ? null : false, cancellationToken);
    }

    private static async Task<bool> IsDirectoryAccountAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        user.AuthSource == DirectoryIdentity.Provider ||
        await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken);

    private static Task<LdapSettings> DirectoryAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new SettingsStore(db, TimeProvider.System).GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);

    /// <summary>Records where the account's current hash came from, so it's kept once the audit entries that show it are pruned.</summary>
    public static async Task RecordAsync(HomePortDb db, User user, bool fromDirectory, CancellationToken cancellationToken)
    {
        var hash = user.PasswordHash;
        await db.Users.Where(u => u.Id == user.Id && u.PasswordHash == hash)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordFromDirectory, fromDirectory), cancellationToken);
        var property = db.Entry(user).Property(u => u.PasswordFromDirectory);
        property.CurrentValue = property.OriginalValue = fromDirectory;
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
    private static bool ChangedPassword(string detail) => Listed(detail).Contains("password");
}
