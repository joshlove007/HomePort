using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>Whether someone can change their own password on <c>/account/security</c>.</summary>
internal enum PasswordChangeOffer
{
    /// <summary>HomePort checks this account's password: it can be changed here.</summary>
    Available,

    /// <summary>The directory checks it (directory account, or sign-in set to the directory only): change it there.</summary>
    Directory,

    /// <summary>No HomePort password (single sign-on, Plex, or an import whose hash couldn't be kept).</summary>
    NoPassword,
}

internal enum PasswordChangeResult
{
    Changed,
    WrongCurrent,
    LockedOut,
    Mismatch,
    TooShort,
    TooLong,
    SameAsCurrent,
    NotOffered,
    ChangedMeanwhile,
    SessionEnded,
    CrossSite,
}

/// <summary>
/// People changing their own password: the current one first, then the new one twice. The rules and hashing are the
/// admin reset's (<see cref="PasswordDialog.MinimumLength"/>, <see cref="UserRules.CheckPassword"/>,
/// <see cref="UserRules.HashPassword"/>); a wrong current password counts towards the sign-in lockout
/// (<see cref="SignInThrottle"/>, per account and per address). A change ends every other session of the account and keeps
/// the one it was made from, and is audited as <c>user.password_change</c>, or
/// <see cref="Auth.LocalAccount.PasswordAction"/> for the Local account (never with a password in it).
/// </summary>
internal static class PasswordChange
{
    public const string AuditAction = "user.password_change";
    public const string FailedAuditAction = "user.password_change.failed";

    /// <summary>
    /// While the directory is used for sign-in, a directory account is one it created (<see cref="User.AuthSource"/>) or
    /// one linked to it since (<paramref name="directoryLinked"/>: a directory sign-in links a local account without
    /// changing its source, and later directory sign-ins overwrite its HomePort password).
    /// </summary>
    public static PasswordChangeOffer Offer(User user, LdapSettings ldap, bool directoryLinked) =>
        user.DirectorySignInDisabled ? (string.IsNullOrEmpty(user.PasswordHash) ? PasswordChangeOffer.NoPassword : PasswordChangeOffer.Available)
        : ldap.Mode == LdapSettings.External || (ldap.UsedForSignIn && (user.AuthSource == DirectoryIdentity.Provider || directoryLinked)) ? PasswordChangeOffer.Directory
        : string.IsNullOrEmpty(user.PasswordHash) ? PasswordChangeOffer.NoPassword
        : PasswordChangeOffer.Available;

    /// <summary><see cref="Offer(User, LdapSettings, bool)"/> with the account's directory link read from the database.</summary>
    public static async Task<PasswordChangeOffer> OfferAsync(HomePortDb db, User user, LdapSettings ldap, CancellationToken cancellationToken) =>
        // SHIP's password is the directory's, so while HomePort follows SHIP it's changed there.
        await Auth.ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken) ? PasswordChangeOffer.Directory
        : Offer(user, ldap, await IsDirectoryLinkedAsync(db, user.Id, cancellationToken));

    private static Task<bool> IsDirectoryLinkedAsync(HomePortDb db, int userId, CancellationToken cancellationToken) =>
        db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == ExternalLoginKinds.Directory, cancellationToken);

    /// <summary>
    /// Changes the caller's password. <paramref name="ended"/> is how many other sessions were signed out. Only the
    /// caller's own account, only from HomePort's own pages (<see cref="CompatFormKey.IsSameOrigin"/>; the form also
    /// carries an antiforgery token).
    /// </summary>
    public static async Task<(PasswordChangeResult Result, int Ended)> ChangeAsync(
        HttpContext http, string? current, string? next, string? confirm, CancellationToken cancellationToken)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return (PasswordChangeResult.CrossSite, 0);
        }

        var services = http.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var throttle = services.GetRequiredService<SignInThrottle>();
        var time = services.GetRequiredService<TimeProvider>();
        var caller = CurrentUser.From(http);
        var user = caller.Id is { } id ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) : null;
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (user is null || caller.SessionId is null || await OfferAsync(db, user, ldap, cancellationToken) != PasswordChangeOffer.Available)
        {
            return (PasswordChangeResult.NotOffered, 0);
        }

        var ip = PasswordSignIn.ClientIp(http);
        var account = SignInThrottle.AccountKey(user.Id);
        if (throttle.IsLockedOut(ip, account))
        {
            return (PasswordChangeResult.LockedOut, 0);
        }

        if (NewPasswordProblem(next, confirm) is { } problem)
        {
            return (problem, 0);
        }

        // Oversized input never reaches the hasher; like a wrong password, it counts towards the lockout.
        var currentFits = !string.IsNullOrEmpty(current) && current.Length <= PasswordSignIn.MaxPasswordLength;
        if (!currentFits || !LocalPasswords.Verify(user, current!, out _))
        {
            var lockedNow = throttle.RecordFailure(ip, account, await store.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken));
            AdminAudit.Add(db, caller, time, FailedAuditAction, $"wrong current password, ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            return (lockedNow ? PasswordChangeResult.LockedOut : PasswordChangeResult.WrongCurrent, 0);
        }

        if (string.Equals(current, next, StringComparison.Ordinal))
        {
            return (PasswordChangeResult.SameAsCurrent, 0);
        }

        var hash = UserRules.HashPassword(user, next!);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        // Signing out meanwhile revokes the session without touching the stamp: check it is still the caller's and active.
        var now = time.GetUtcNow().UtcDateTime;
        if (await SessionConsole.ResolveOwnerAsync(db, caller, now, cancellationToken) is null)
        {
            return (PasswordChangeResult.SessionEnded, 0);
        }

        // Only over the hash and stamp just checked: a reset, block or sign-out-everywhere that committed meanwhile wins.
        // A directory sign-in that linked the account meanwhile makes it a directory account.
        if (ldap.UsedForSignIn && await IsDirectoryLinkedAsync(db, user.Id, cancellationToken))
        {
            return (PasswordChangeResult.NotOffered, 0);
        }

        var written = await db.Users
            .Where(u => u.Id == user.Id && u.PasswordHash == user.PasswordHash && u.SecurityStamp == user.SecurityStamp && !u.Locked && !u.Disabled)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, hash).SetProperty(x => x.PasswordFromDirectory, false), cancellationToken);
        if (written != 1)
        {
            return (PasswordChangeResult.ChangedMeanwhile, 0);
        }

        // Rotates the security stamp too, so pending two-factor challenges end.
        var ended = await UserRules.RevokeSessionsAfterPasswordChangeAsync(db, caller, user.Id, now, cancellationToken);
        AdminAudit.Add(db, caller, time, user.IsLocalAccount ? Auth.LocalAccount.PasswordAction : AuditAction, $"{AdminAudit.Describe("User", user.Id, user.Username, ["password"])}; {ended.ToString(System.Globalization.CultureInfo.InvariantCulture)} other session(s) signed out");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        throttle.RecordSuccess(account);
        return (PasswordChangeResult.Changed, ended);
    }

    /// <summary>The admin reset's rules for a new password, plus typing it the same way twice.</summary>
    internal static PasswordChangeResult? NewPasswordProblem(string? next, string? confirm) =>
        string.IsNullOrEmpty(next) || next.Length < PasswordDialog.MinimumLength ? PasswordChangeResult.TooShort
        : UserRules.CheckPassword(next) is not null ? PasswordChangeResult.TooLong
        : !string.Equals(next, confirm, StringComparison.Ordinal) ? PasswordChangeResult.Mismatch
        : null;
}
