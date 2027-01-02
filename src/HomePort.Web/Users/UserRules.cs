using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// Validation and guard rules for user accounts, shared by the admin page and the compat routes
/// (docs/spec/api/users-groups.md, docs/spec/auth-and-sso.md §9).
/// </summary>
internal static partial class UserRules
{
    public const int UsernameLimit = 50;
    public const int EmailLimit = 50;
    public const int PasswordLimit = 200;

    /// <summary>The rule of <see cref="IsAllowedUsername"/> as an input's <c>pattern</c> (browsers use the <c>v</c> flag).</summary>
    public const string UsernameHtmlPattern = @"[A-Za-z0-9][A-Za-z0-9._\-]+";

    /// <summary>The same rule in a few words, for under the field.</summary>
    public const string UsernameHint = "Letters, digits, dots, dashes and underscores.";

    public const string UsernameRefused = "user.invalid-username";

    /// <summary>Where an account came from when HomePort created it with a password (see <see cref="User.AuthSource"/>).</summary>
    public const string LocalSource = "local";

    /// <summary>
    /// Accounts whose password HomePort checks, so an admin can reset it: local ones, imported Organizr ones (their
    /// bcrypt hash, or none when it was in an unknown format), directory ones (their local password is what <c>both</c>
    /// falls back to while the directory is down, and an admin's is never synced from the directory), and any other
    /// account that has a password anyway (one set with <c>admin set-password</c>). They keep their
    /// <see cref="User.AuthSource"/>. Accounts single sign-on created have no password until then.
    /// </summary>
    public static bool HasHomePortPassword(User user) =>
        user.AuthSource is LocalSource or HomePort.Import.OrganizrImport.ImportedAuthSource or DirectoryIdentity.Provider ||
        !string.IsNullOrEmpty(user.PasswordHash);

    private static readonly PasswordHasher<User> Hasher = new();

    /// <summary>
    /// What a new user name may be, whoever makes it: 2 to 50 letters, digits, dots, dashes and underscores, starting with
    /// a letter or digit, which every app behind HomePort can take. Nothing that looks like an email address (so it can't
    /// pose as someone else's) and not <c>guest</c>, the name forward auth gives guests. Only for names people choose here:
    /// names an account already has, and those a directory, SHIP, single sign-on or an import brings, are never refused.
    /// </summary>
    public static bool IsAllowedUsername(string username) =>
        UsernamePattern().IsMatch(username) && !username.Equals("guest", StringComparison.OrdinalIgnoreCase);

    /// <summary>Why <paramref name="username"/> can't be a new name (<see cref="IsAllowedUsername"/>), or null.</summary>
    /// <param name="current">The name the account has now, which stays allowed (its capitals may change), or null.</param>
    public static string? UsernameProblem(string username, string? current) =>
        IsAllowedUsername(username) || (current is not null && UserIdentifier.KeyOf(username) == UserIdentifier.KeyOf(current)) ? null
        : username.Equals("guest", StringComparison.OrdinalIgnoreCase) ? "HomePort uses the name guest for people who aren't signed in. Choose another one"
        : $"A user name is 2 to {UsernameLimit} letters (a to z), digits, dots, dashes or underscores, starting with a letter or digit";

    private static AdminError? CheckNewUsername(string username, string? current) =>
        UsernameProblem(username, current) is { } problem ? new AdminError(StatusCodes.Status422UnprocessableEntity, problem, Code: UsernameRefused) : null;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{1,49}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();

    /// <summary>Checks the fields of a new account (the POST /api/v2/users rules) and builds it in the default group.</summary>
    public static async Task<(User? User, AdminError? Error)> CreateAsync(
        HomePortDb db, string? username, string? password, string? email, bool emailRequired, TimeProvider time, CancellationToken cancellationToken, bool localAccount = false)
    {
        if (!localAccount && await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return (null, ShipMode.AddInShip);
        }

        username = username?.Trim();
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        var conflict = StatusCodes.Status409Conflict;
        if (string.IsNullOrEmpty(username))
        {
            return (null, new AdminError(conflict, "Username was not supplied"));
        }

        if (string.IsNullOrEmpty(password))
        {
            return (null, new AdminError(conflict, "Password was not supplied"));
        }

        if (email is null && emailRequired)
        {
            return (null, new AdminError(conflict, "Email was set not supplied"));
        }

        if (username.Length > UsernameLimit || email?.Length > EmailLimit || password.Length > PasswordLimit)
        {
            return (null, AdminError.OverLimit(username.Length > UsernameLimit ? UsernameLimit : email?.Length > EmailLimit ? EmailLimit : PasswordLimit));
        }

        if (email is not null && !IsValidEmail(email))
        {
            return (null, InvalidEmail(email));
        }

        if (User.IsReservedEmail(email))
        {
            return (null, ReservedEmail(email!));
        }

        // Either value may clash with either column, as in Organizr, and with anyone's principal name.
        if (await AccountLookup.TakenByAsync(db, username, 0, cancellationToken) is not null ||
            (email is not null && await AccountLookup.TakenByAsync(db, email, 0, cancellationToken) is not null))
        {
            return (null, new AdminError(conflict, $"Username: {username} or Email: {email} is already taken"));
        }

        if (CheckNewUsername(username, null) is { } refused)
        {
            return (null, refused);
        }

        var defaultGroup = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var user = new User
        {
            Username = username,
            Email = email,
            GroupId = defaultGroup,
            Image = email is null ? null : GravatarUrl(email),
            Created = time.GetUtcNow().UtcDateTime,
            AuthSource = LocalSource,
        };
        user.PasswordHash = HashPassword(user, password);
        user.PasswordFromDirectory = false;
        return (user, null);
    }

    /// <summary>
    /// Every change of an account's email goes through here. Password reset links already sent went to the old address:
    /// they're deleted for good, so changing the address away and back can't bring one back. (The importer rotates the
    /// security stamp of every account it rewrites, which ends them as well.) <paramref name="caller"/> is who changes it,
    /// null for a sync: the save writes an entry of its own for an Admin's address (<see cref="AdminEmailChanges"/>).
    /// </summary>
    public static async Task SetEmailAsync(HomePortDb db, User user, string? email, CurrentUser? caller, CancellationToken cancellationToken)
    {
        db.AccountsChangedBy = caller is null ? null : new(caller.Id, caller.Username);
        if (!string.Equals(email, user.Email, StringComparison.Ordinal) && user.Id > 0)
        {
            await db.AccountTokens.Where(t => t.UserId == user.Id && t.Purpose == AccountToken.ResetPurpose).ExecuteDeleteAsync(cancellationToken);
        }

        user.Email = email;
    }

    /// <summary>
    /// A username change: not empty, at most 50, not a name a directory or single sign-on provider manages for this
    /// account (<see cref="UserIdentity"/>), not used as another user's username, principal name or email, and allowed for
    /// new names (<see cref="IsAllowedUsername"/>) unless it's the one the account has.
    /// </summary>
    public static async Task<AdminError?> CheckUsernameAsync(HomePortDb db, string? username, int userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Username was set but empty");
        }

        if (username.Length > UsernameLimit)
        {
            return AdminError.OverLimit(UsernameLimit);
        }

        // Under another name nobody would find the way in when they need it.
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsLocalAccount, cancellationToken) is { } local && local.Username != username)
        {
            return LocalAccount.OnItsPage;
        }

        if (await ManagedChangeAsync(db, userId, IdentityField.Username, username, u => u.Username, cancellationToken) is { } readOnly)
        {
            return readOnly;
        }

        if (await AccountLookup.TakenByAsync(db, username, userId, cancellationToken) is not null)
        {
            return new AdminError(StatusCodes.Status409Conflict, $"Username: {username} is already taken");
        }

        var current = userId <= 0 ? null : await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Username).FirstOrDefaultAsync(cancellationToken);
        return CheckNewUsername(username, current);
    }

    /// <summary>
    /// An email change: not empty, at most 50, valid, not an address a directory or single sign-on provider manages for
    /// this account, not used as another user's email, principal name or username.
    /// </summary>
    public static async Task<AdminError?> CheckEmailAsync(HomePortDb db, string? email, int userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Email was set but empty");
        }

        if (email.Length > EmailLimit)
        {
            return AdminError.OverLimit(EmailLimit);
        }

        if (!IsValidEmail(email))
        {
            return InvalidEmail(email);
        }

        if (User.IsReservedEmail(email))
        {
            return ReservedEmail(email);
        }

        if (await ManagedChangeAsync(db, userId, IdentityField.Email, email, u => u.Email, cancellationToken) is { } readOnly)
        {
            return readOnly;
        }

        return await AccountLookup.TakenByAsync(db, email, userId, cancellationToken) is not null
            ? new AdminError(StatusCodes.Status409Conflict, $"Email: {email} is already taken")
            : null;
    }

    /// <summary>
    /// Setting an account's email to <paramref name="email"/>, where null or blank clears it: the rules of
    /// <see cref="CheckEmailAsync"/> for an address, and for clearing only that no source manages the address.
    /// </summary>
    public static async Task<AdminError?> CheckEmailChangeAsync(HomePortDb db, string? email, int userId, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(email)
            ? await ManagedChangeAsync(db, userId, IdentityField.Email, null, u => u.Email, cancellationToken)
            : await CheckEmailAsync(db, email.Trim(), userId, cancellationToken);

    // A managed field may be sent back as it is (a profile form does that), never changed.
    private static async Task<AdminError?> ManagedChangeAsync(
        HomePortDb db, int userId, IdentityField field, string? value, System.Linq.Expressions.Expression<Func<User, string?>> current, CancellationToken cancellationToken)
    {
        if (userId <= 0)
        {
            return null;
        }

        var stored = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(current).FirstOrDefaultAsync(cancellationToken);
        return string.Equals(stored, value, StringComparison.Ordinal) ? null : await UserIdentity.CheckEditableAsync(db, userId, field, cancellationToken);
    }

    public static AdminError? CheckPassword(string? password) =>
        string.IsNullOrEmpty(password) ? new AdminError(StatusCodes.Status409Conflict, "Password was set but empty")
        : password.Length > PasswordLimit ? AdminError.OverLimit(PasswordLimit)
        : null;

    /// <summary>Only admins may change an admin's account (edit, reset password, sign out, delete).</summary>
    public static AdminError? CheckCanManage(CurrentUser caller, User target) =>
        target.GroupId == GroupLevels.Admin && caller.GroupId != GroupLevels.Admin
            ? new AdminError(StatusCodes.Status401Unauthorized, "Cannot update admin unless you are admin")
            : null;

    /// <summary>
    /// Moving <paramref name="target"/> to <paramref name="groupId"/>. Only co-admins and admins change groups, only admins
    /// make admins, nobody changes their own group, and the last admin can't be demoted.
    /// </summary>
    public static async Task<AdminError?> CheckGroupChangeAsync(HomePortDb db, CurrentUser caller, User target, int groupId, CancellationToken cancellationToken)
    {
        if (groupId == target.GroupId)
        {
            return null;
        }

        if (target.IsLocalAccount)
        {
            return new AdminError(StatusCodes.Status409Conflict, "The Local account is always an Admin. Delete it on Admin > Single sign-on > Local account if you don't want it any more.");
        }

        if (await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return ShipMode.LevelFromShip;
        }

        var unauthorized = StatusCodes.Status401Unauthorized;
        if (!caller.Meets(GroupLevels.CoAdmin))
        {
            return new AdminError(unauthorized, "Cannot change your own group_id");
        }

        if (groupId == GroupLevels.Admin && caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(unauthorized, "Only admins can make others admins");
        }

        if (caller.Id == target.Id)
        {
            return new AdminError(unauthorized, "Cannot change your own group_id");
        }

        if (CheckCanManage(caller, target) is { } notAdmin)
        {
            return notAdmin;
        }

        if (!await db.Groups.AnyAsync(g => g.Id == groupId, cancellationToken))
        {
            return new AdminError(StatusCodes.Status404NotFound, "group_id does not exist");
        }

        if (await IsLastAdminAsync(db, target, cancellationToken))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Cannot remove the last admin");
        }

        if (groupId > GroupLevels.CoAdmin || groupId >= target.GroupId)
        {
            return null;
        }

        // Admin directory sign-in needs a directory account, so a linked account that isn't one would be left with no way
        // in, or with a copy of its directory password as an Admin's. The admin decides which it is first.
        if (target.AuthSource != DirectoryIdentity.Provider &&
            await db.ExternalLogins.AnyAsync(l => l.UserId == target.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken))
        {
            return new AdminError(StatusCodes.Status409Conflict,
                $"{target.Username} has a directory link but isn't a directory account. Choose Make local first, then Link to directory if they should sign in with the directory.");
        }

        // Nor may a promotion keep a copy of a directory password on an account the directory doesn't sign in, linked or
        // not: it would be an Admin's password. Dropping it could leave no way in, so the admin chooses.
        return !await Auth.DirectoryPasswordCopy.DirectorySignsInAsync(db, target, cancellationToken) &&
               await Auth.DirectoryPasswordCopy.IsKeptOnPromotionAsync(db, target, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict,
                $"{target.Username}'s saved password is a copy of their directory password. Set a new password for them first, or Link to directory.")
            : null;
    }

    /// <summary>Disabling or locking an account: never your own, never the last admin.</summary>
    public static async Task<AdminError?> CheckDisableAsync(HomePortDb db, CurrentUser caller, User target, CancellationToken cancellationToken)
    {
        if (caller.Id == target.Id)
        {
            return new AdminError(StatusCodes.Status409Conflict, "Cannot disable or lock your own user");
        }

        if (target.IsLocalAccount)
        {
            return new AdminError(StatusCodes.Status409Conflict, "The Local account is for emergencies, so it can't be disabled or locked. Delete it on Admin > Single sign-on > Local account if you don't want it any more.");
        }

        return CheckCanManage(caller, target)
            ?? (await IsLastAdminAsync(db, target, cancellationToken) ? new AdminError(StatusCodes.Status409Conflict, "Cannot disable or lock the last admin") : null);
    }

    public static async Task<AdminError?> CheckDeleteAsync(HomePortDb db, CurrentUser caller, User target, CancellationToken cancellationToken, bool onItsPage = false)
    {
        if (target.IsLocalAccount && !onItsPage)
        {
            return LocalAccount.OnItsPage;
        }

        if (caller.Id == target.Id)
        {
            return new AdminError(StatusCodes.Status409Conflict, "Cannot delete your own user");
        }

        if (target.GroupId == GroupLevels.Admin && caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status401Unauthorized, "Cannot delete admin unless you are admin");
        }

        return await IsLastAdminAsync(db, target, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, "Cannot delete the last admin")
            : await ShipMode.CheckDeleteAsync(db, target, cancellationToken);
    }

    /// <summary>
    /// Removes the user's sessions, SSO links and per-user secrets (two-factor, Plex token), takes them out of every app's
    /// "Also allow these users", then removes the user. Their speed test results stay (admins see them) but are
    /// detached, so a later account with the same id doesn't inherit them.
    /// </summary>
    public static async Task DeleteAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var secretPrefix = IdentityProtectionNames.HomePort.UserSecrets(user.Id);
        await db.Sessions.Where(s => s.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        await db.ExternalLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        await db.Secrets.Where(s => s.Name.StartsWith(secretPrefix)).ExecuteDeleteAsync(cancellationToken);
        await db.SpeedtestResults.Where(r => r.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, (int?)null), cancellationToken);
        await db.ChatMessages.Where(m => m.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.UserId, (int?)null), cancellationToken);
        await db.Invites.Where(i => i.CreatedByUserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedByUserId, (int?)null), cancellationToken);
        foreach (var app in (await db.GatedApps.ToListAsync(cancellationToken)).Where(a => a.AllowedUserIds.Contains(user.Id)))
        {
            app.AllowedUserIds = [.. app.AllowedUserIds.Where(id => id != user.Id)];
        }

        db.Users.Remove(user);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// "Sign out everywhere": revokes every session of the user not already revoked, except <paramref name="keepSessionId"/>,
    /// and rotates the user's security stamp so pending two-factor challenges end too. Expired sessions are revoked as
    /// well (a later Organizr re-import can extend an imported session's expiry, never un-revoke it), but only those
    /// still valid at <paramref name="now"/> are counted. Returns that count.
    /// </summary>
    public static async Task<int> RevokeSessionsAsync(HomePortDb db, int userId, DateTime now, CancellationToken cancellationToken, string? keepSessionId = null)
    {
        // Callers usually run inside AdminWrite's transaction; otherwise take one here so the count matches what's revoked.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        var stamp = User.NewSecurityStamp();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, stamp), cancellationToken);
        var sessions = db.Sessions.Where(s => s.UserId == userId && !s.Revoked && s.Id != keepSessionId);
        var count = await sessions.CountAsync(s => s.Expires > now, cancellationToken);
        await sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return count;
    }

    /// <summary>
    /// After a password change every other session of the user ends: all of them when someone else set it, all but the
    /// caller's current one when the user changed their own.
    /// </summary>
    public static Task<int> RevokeSessionsAfterPasswordChangeAsync(HomePortDb db, CurrentUser caller, int userId, DateTime now, CancellationToken cancellationToken) =>
        RevokeSessionsAsync(db, userId, now, cancellationToken, caller.Id == userId ? caller.SessionId : null);

    /// <summary>ASP.NET Core Identity's PBKDF2 format, what HomePort's own sign-in verifies.</summary>
    public static string HashPassword(User user, string password) => Hasher.HashPassword(user, password);

    /// <summary>
    /// Call when <paramref name="caller"/> has actually changed <paramref name="user"/>'s username or email. Only a full
    /// Admin editing someone else vouches for the new value (<see cref="User.IdentifiersTrusted"/> becomes true); when
    /// people change their own, or a Co-Admin changes anyone's, single sign-on no longer links to the account by them
    /// automatically (docs/spec/auth-and-sso.md §9 item 7). <see cref="User.AuthSource"/> stays the account's origin.
    /// <paramref name="caller"/> must carry the group as it is now, as the compat routes and admin pages have it. An API
    /// token acts for an Admin but is never one here: what it changes isn't trusted. The Local account's never is.
    /// </summary>
    public static void NoteIdentifierChange(CurrentUser caller, User user) =>
        user.IdentifiersTrusted = !user.IsLocalAccount && caller.Id != user.Id && caller.GroupId == GroupLevels.Admin && !caller.IsScopedToken;

    /// <summary>
    /// Whether two usernames or emails are the same the way the database compares them (SQLite NOCASE folds ASCII A-Z
    /// only), so "Änne" and "änne" differ here too.
    /// </summary>
    public static bool SameIdentifier(string? a, string? b) =>
        a is null || b is null ? a == b : string.Equals(FoldAscii(a), FoldAscii(b), StringComparison.Ordinal);

    private static string FoldAscii(string text) =>
        string.Create(text.Length, text, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
            }
        });

    public static bool IsValidEmail(string email) =>
        MailAddress.TryCreate(email, out var address) && address.Address == email && address.Host.Length > 0;

    /// <summary>Gravatar's default-avatar URL for an email (Gravatar accepts SHA-256 hashes of the trimmed, lower-case address).</summary>
    public static string GravatarUrl(string email)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())));
        return string.Create(CultureInfo.InvariantCulture, $"https://www.gravatar.com/avatar/{hash}?s=100&d=mm");
    }

    private static AdminError ReservedEmail(string email) => new(StatusCodes.Status409Conflict, $"Email: {email} is reserved");

    private static AdminError InvalidEmail(string email) =>
        new(StatusCodes.Status409Conflict, "Email is not a valid email", new Dictionary<string, string> { ["email"] = email });

    // Locked and disabled admins can't sign in, so they don't count as remaining admins.
    private static async Task<bool> IsLastAdminAsync(HomePortDb db, User target, CancellationToken cancellationToken) =>
        target.GroupId == GroupLevels.Admin &&
        !await db.Users.AnyAsync(u => u.Id != target.Id && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked, cancellationToken);
}
