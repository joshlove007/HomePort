using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Mail;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>What the Users page's dialog edits. The password is only used when adding.</summary>
public sealed class UserForm
{
    /// <summary>The account being edited; 0 when adding.</summary>
    public int Id { get; set; }

    public string Username { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string? DisplayName { get; set; }

    public string? PrincipalName { get; set; }

    /// <summary>Other email addresses, one per line (commas and spaces work too).</summary>
    public string? OtherEmails { get; set; }

    public string Password { get; set; } = string.Empty;

    public int GroupId { get; set; }

    /// <summary>The Users page's confirmation for making someone an Admin or Co-Admin; never saved.</summary>
    public string? ConfirmCode { get; set; }

    public bool Locked { get; set; }

    public bool Disabled { get; set; }

    public static UserForm From(User user) => new()
    {
        Id = user.Id,
        Username = user.Username,
        Email = user.Email,
        DisplayName = user.DisplayName,
        PrincipalName = user.PrincipalName,
        OtherEmails = string.Join('\n', user.OtherEmailList()),
        GroupId = user.GroupId,
        Locked = user.Locked,
        Disabled = user.Disabled,
    };

    /// <summary>The other addresses as a list.</summary>
    public IEnumerable<string> OtherEmailList() =>
        (OtherEmails ?? string.Empty).Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// The Users page's add and save, as the caller runs them inside its write transaction (<c>AdminPage.ChangeAsync</c>).
/// Fields a directory or single sign-on provider manages can't change here, whoever saves (<see cref="UserIdentity"/>).
/// </summary>
internal static class UserFormSave
{
    public const string PromoteOnUsersPage = "Make someone an Admin or Co-Admin on the Users page, where you confirm it's you.";

    /// <summary>
    /// Making someone an Admin or Co-Admin (adding them as one, or moving them up to one) on the Users page: the person
    /// confirms it's them (<see cref="FreshCode"/>, with <see cref="UserForm.ConfirmCode"/>). A new admin could confirm
    /// sensitive actions with a code of their own, so whoever holds a session could otherwise get past that check.
    /// </summary>
    /// <param name="userId">The account being edited; null when adding.</param>
    public static async Task<AdminError?> ConfirmPromotionAsync(IServiceProvider services, CurrentUser caller, int? userId, UserForm form, CancellationToken cancellationToken)
    {
        if (form.GroupId > GroupLevels.CoAdmin)
        {
            return null;
        }

        var call = AdminCall.ForPage(services, caller);
        if (userId is { } id)
        {
            // Not a move up (or no such account, which the save itself reports).
            var current = await call.Db.Users.Where(u => u.Id == id).Select(u => (int?)u.GroupId).FirstOrDefaultAsync(cancellationToken);
            if (current is null || form.GroupId >= current)
            {
                return null;
            }
        }

        return await new Confirmation(form.ConfirmCode).RequireAsync(call, "promote-code", cancellationToken);
    }

    /// <summary>
    /// Whether a person (not a token, which <see cref="AdminCall.HighRisk"/> covers) moving someone up to
    /// <paramref name="groupId"/> outside the Users page is refused: that has nowhere to confirm it's them.
    /// </summary>
    public static async Task<bool> PromotionNeedsPageAsync(IServiceProvider services, int fromGroupId, int groupId, CancellationToken cancellationToken) =>
        groupId <= GroupLevels.CoAdmin && groupId < fromGroupId && (await StepUp.SettingsAsync(services, cancellationToken)).Required;

    public static async Task<AdminError?> CreateAsync(HomePortDb db, CurrentUser caller, UserForm form, TimeProvider time, int minimumPasswordLength, CancellationToken cancellationToken)
    {
        if (form.Password.Length > 0 && form.Password.Length < minimumPasswordLength)
        {
            return new AdminError(StatusCodes.Status409Conflict, $"Use a password of at least {minimumPasswordLength} characters");
        }

        var (user, error) = await UserRules.CreateAsync(db, form.Username, form.Password, form.Email, emailRequired: false, time, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (await UserRules.CheckGroupChangeAsync(db, caller, user!, form.GroupId, cancellationToken) is { } groupError)
        {
            return groupError;
        }

        user!.GroupId = form.GroupId;
        (user.Locked, user.Disabled) = (form.Locked, form.Disabled);
        var changed = new List<string>();
        if (await ApplyIdentityAsync(db, user, form, changed, cancellationToken) is { } identityError)
        {
            return identityError;
        }

        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        AdminAudit.Add(db, caller, time, "user.create", AdminAudit.Describe("User", user.Id, user.Username, changed) + AdminAudit.InGroup(user.GroupId));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public static async Task<AdminError?> UpdateAsync(HomePortDb db, MailOutbox outbox, CurrentUser caller, int id, UserForm form, TimeProvider time, CancellationToken cancellationToken)
    {
        var user = await db.Users.FindAsync([id], cancellationToken);
        if (user is null)
        {
            return new AdminError(StatusCodes.Status404NotFound, "User was not found");
        }

        if (UserRules.CheckCanManage(caller, user) is { } notAdmin)
        {
            return notAdmin;
        }

        var known = MailAddresses.Of(user);
        var othersChange = OtherEmailChanges.Differ(user, form.OtherEmailList());
        if (othersChange && caller.Id == id)
        {
            return new AdminError(StatusCodes.Status409Conflict, "Change your own other email addresses on your profile page, where you confirm with your password.");
        }
        var changed = new List<string>();
        var identifierChanged = false;
        var username = form.Username.Trim();
        if (!string.Equals(username, user.Username, StringComparison.Ordinal))
        {
            if (await UserRules.CheckUsernameAsync(db, username, user.Id, cancellationToken) is { } usernameError)
            {
                return usernameError;
            }

            identifierChanged |= !UserRules.SameIdentifier(username, user.Username);
            user.Username = username;
            changed.Add("username");
        }

        // An emptied box clears the address, which a directory or provider that manages it refuses like any change.
        var email = string.IsNullOrWhiteSpace(form.Email) ? null : form.Email.Trim();
        if (!string.Equals(email, user.Email, StringComparison.Ordinal))
        {
            if (await UserRules.CheckEmailChangeAsync(db, email, user.Id, cancellationToken) is { } emailError)
            {
                return emailError;
            }

            identifierChanged |= !UserRules.SameIdentifier(email, user.Email);
            await UserRules.SetEmailAsync(db, user, email, cancellationToken);
            changed.Add("email");
        }

        if (identifierChanged)
        {
            UserRules.NoteIdentifierChange(caller, user);
        }

        if (await ApplyIdentityAsync(db, user, form, changed, cancellationToken) is { } identityError)
        {
            return identityError;
        }

        if (form.GroupId != user.GroupId)
        {
            if (await UserRules.CheckGroupChangeAsync(db, caller, user, form.GroupId, cancellationToken) is { } groupError)
            {
                return groupError;
            }

            var previousGroup = user.GroupId;
            user.GroupId = form.GroupId;
            changed.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {previousGroup} to {form.GroupId}"));
            if (await Auth.DirectoryGroups.DirectoryGroupSync.ForgetPasswordCopyOnPromotionAsync(db, user, previousGroup, form.GroupId, cancellationToken))
            {
                changed.Add(Auth.DirectoryGroups.DirectoryGroupSync.PasswordCleared);
            }
        }

        if ((form.Locked && !user.Locked) || (form.Disabled && !user.Disabled))
        {
            if (await UserRules.CheckDisableAsync(db, caller, user, cancellationToken) is { } disableError)
            {
                return disableError;
            }

            // Locking or disabling ends anything pending for the account (see User.SecurityStamp).
            user.RotateSecurityStamp();
        }

        if (user.Disabled && !form.Disabled && await Auth.ShipDirectory.ShipMode.IsBlockedAsync(db, user.Id, cancellationToken))
        {
            return Auth.ShipDirectory.ShipMode.BlockedInShip;
        }

        if (form.Locked != user.Locked)
        {
            user.Locked = form.Locked;
            changed.Add("locked");
        }

        if (form.Disabled != user.Disabled)
        {
            user.Disabled = form.Disabled;
            changed.Add("disabled");
            // From now on it's an Admin's choice, so following SHIP never undoes it for an old reason of its own.
            foreach (var followed in await db.ShipAccounts.Where(a => a.UserId == user.Id && a.BlockedReason != null).ToListAsync(cancellationToken))
            {
                followed.BlockedReason = null;
            }
        }

        AdminAudit.Add(db, caller, time, "user.update", AdminAudit.Describe("User", user.Id, user.Username, changed));
        if (othersChange && changed.Contains("other emails"))
        {
            OtherEmailChanges.Announce(db, outbox, known, user.Username);
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Sets a new HomePort password for account <paramref name="id"/> and signs it out everywhere (but the caller's own session).</summary>
    public static async Task<AdminError?> SetPasswordAsync(HomePortDb db, CurrentUser caller, int id, string password, TimeProvider time, CancellationToken cancellationToken)
    {
        var user = await db.Users.FindAsync([id], cancellationToken);
        if (user is null)
        {
            return new AdminError(StatusCodes.Status404NotFound, "User was not found");
        }

        // Their own takes their current password, which only the account page asks for.
        if (caller.Id == id && caller.SessionId is not null)
        {
            return new AdminError(StatusCodes.Status409Conflict,
                "Change your own password under Account > Security, with your current one. If you don't know it, ask another Admin or use \"admin set-password\" on the server.");
        }

        if (!UserRules.HasHomePortPassword(user))
        {
            return new AdminError(StatusCodes.Status409Conflict, "This account has no HomePort password to reset");
        }

        if ((UserRules.CheckCanManage(caller, user) ?? (user.IsLocalAccount ? Auth.LocalAccount.OnItsPage : UserRules.CheckPassword(password))) is { } error)
        {
            return error;
        }

        if (await Auth.ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken))
        {
            return Auth.ShipDirectory.ShipMode.PasswordInShip;
        }

        user.PasswordHash = UserRules.HashPassword(user, password);
        user.PasswordFromDirectory = false;
        user.RotateSecurityStamp();
        AdminAudit.Add(db, caller, time, "user.password-reset", AdminAudit.Describe("User", user.Id, user.Username));
        await db.SaveChangesAsync(cancellationToken);
        await UserRules.RevokeSessionsAfterPasswordChangeAsync(db, caller, user.Id, time.GetUtcNow().UtcDateTime, cancellationToken);
        return null;
    }

    /// <summary>Deletes account <paramref name="id"/> with everything that's only theirs; nothing when it's gone already.</summary>
    public static async Task<AdminError?> DeleteAsync(HomePortDb db, CurrentUser caller, int id, TimeProvider time, CancellationToken cancellationToken)
    {
        var target = await db.Users.FindAsync([id], cancellationToken);
        if (target is null)
        {
            return null;
        }

        if (await UserRules.CheckDeleteAsync(db, caller, target, cancellationToken) is { } error)
        {
            return error;
        }

        await UserRules.DeleteAsync(db, target, cancellationToken);
        AdminAudit.Add(db, caller, time, "user.delete", AdminAudit.Describe("User", target.Id, target.Username));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static async Task<AdminError?> ApplyIdentityAsync(HomePortDb db, User user, UserForm form, List<string> changed, CancellationToken cancellationToken) =>
        await UserIdentityEdits.SetDisplayNameAsync(db, user, form.DisplayName, changed, cancellationToken)
        ?? await UserIdentityEdits.SetPrincipalNameAsync(db, user, form.PrincipalName, changed, cancellationToken)
        ?? await UserIdentityEdits.SetOtherEmailsAsync(db, user, form.OtherEmailList(), changed, cancellationToken);
}
