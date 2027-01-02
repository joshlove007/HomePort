using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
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
    /// Whether saving <paramref name="form"/> (over <paramref name="user"/>; null when adding) changes who can act as an Admin
    /// or Co-Admin: it makes or unmakes one, locks or disables one or lets them back in, or changes a name one signs in with or
    /// an address their password reset goes to. The person then confirms it's them (<see cref="SignInProof"/>), since that lasts longer than the session it's done in.
    /// </summary>
    public static bool NeedsProof(User? user, UserForm form) =>
        (form.GroupId <= GroupLevels.CoAdmin && (user is null || form.GroupId < user.GroupId)) ||
        (user?.GroupId <= GroupLevels.CoAdmin &&
            (form.GroupId != user.GroupId || form.Locked != user.Locked || form.Disabled != user.Disabled ||
             !string.Equals(form.Username.Trim(), user.Username, StringComparison.Ordinal) || Differs(form.Email, user.Email) ||
             Differs(form.PrincipalName, user.PrincipalName) || OtherEmailChanges.Differ(user, form.OtherEmailList())));

    /// <summary>Whether setting this account's password or resetting its two-factor sign-in needs the person to confirm it's them.</summary>
    public static async Task<bool> IsAdminAsync(HomePortDb db, int id, CancellationToken cancellationToken) =>
        await db.Users.AnyAsync(u => u.Id == id && u.GroupId <= GroupLevels.CoAdmin, cancellationToken);

    /// <summary>
    /// A save on the Users page, once they confirmed it's them where <see cref="NeedsProof"/> says so.
    /// </summary>
    /// <param name="userId">The account being edited; null when adding.</param>
    public static async Task<AdminError?> GuardAsync(
        IServiceProvider services, CurrentUser caller, int? userId, UserForm form, Func<Task<AdminError?>> save, CancellationToken cancellationToken)
    {
        var user = userId is null ? null : await services.GetRequiredService<HomePortDb>().Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        // No such account is for the save itself to report.
        return (userId is null || user is not null) && NeedsProof(user, form)
            ? await SignInProof.GuardAsync(AdminCall.ForPage(services, caller), ConfirmGroup.People, null, ProofPurpose, save, cancellationToken)
            : await save();
    }

    /// <summary><see cref="GuardAsync"/> for what else changes how an Admin or Co-Admin signs in: a password, two-factor sign-in, links.</summary>
    public static async Task<AdminError?> GuardAdminAsync(
        IServiceProvider services, CurrentUser caller, int id, string? code, Func<Task<AdminError?>> change, CancellationToken cancellationToken) =>
        await IsAdminAsync(services.GetRequiredService<HomePortDb>(), id, cancellationToken)
            ? await SignInProof.GuardAsync(AdminCall.ForPage(services, caller), ConfirmGroup.People, code, ProofPurpose, change, cancellationToken)
            : await change();

    /// <summary>
    /// <see cref="GuardAdminAsync"/> for ending an account or its sessions: another Admin's or Co-Admin's asks, as changing it does.
    /// Signing yourself out never asks.
    /// </summary>
    public static Task<AdminError?> GuardOtherAdminAsync(
        IServiceProvider services, CurrentUser caller, int id, Func<Task<AdminError?>> change, CancellationToken cancellationToken) =>
        caller.Id == id ? change() : GuardAdminAsync(services, caller, id, null, change, cancellationToken);

    private const string ProofPurpose = "promote-code";

    private static bool Differs(string? typed, string? stored) =>
        !string.Equals(string.IsNullOrWhiteSpace(typed) ? null : typed.Trim(), string.IsNullOrEmpty(stored) ? null : stored, StringComparison.Ordinal);

    /// <summary>
    /// Whether a person (not a token, which <see cref="AdminCall.HighRisk"/> covers) moving someone up to
    /// <paramref name="groupId"/> outside the Users page is refused: that has nowhere to confirm it's them.
    /// </summary>
    public static async Task<bool> PromotionNeedsPageAsync(IServiceProvider services, int fromGroupId, int groupId, CancellationToken cancellationToken) =>
        groupId <= GroupLevels.CoAdmin && groupId < fromGroupId && await StepUp.SettingsAsync(services, cancellationToken) is { Required: true } settings &&
        settings.ChoiceFor(ConfirmGroup.People) != ConfirmChoice.Never;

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
            changed.Add(AdminEmailChanges.InEntry(user.Email, email));
            await UserRules.SetEmailAsync(db, user, email, caller, cancellationToken);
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

        if (form.Locked != user.Locked)
        {
            user.Locked = form.Locked;
            changed.Add("locked");
            await EndSessionsAsync(db, user, time, changed, cancellationToken);
        }

        if (form.Disabled && !user.Disabled)
        {
            user.Disabled = true;
            changed.Add("disabled");
            await ForgetShipReasonAsync(db, user, cancellationToken);
            await EndSessionsAsync(db, user, time, changed, cancellationToken);
            await RevokeTokensAsync(db, user, time, changed, cancellationToken);
        }
        else if (user.Disabled && !form.Disabled && await EnableAsync(db, user, time, changed, cancellationToken) is { } refused)
        {
            return refused;
        }

        AdminAudit.Add(db, caller, time, "user.update", AdminAudit.Describe("User", user.Id, user.Username, changed));
        if (othersChange && changed.Contains("other emails"))
        {
            OtherEmailChanges.Announce(db, outbox, known, user.Username);
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Takes away HomePort's lock on an account, or its block, and leaves everything else about it as it is, also what the
    /// form would tidy up. By the same rules as the form: for an Admin or Co-Admin the person confirms it's them
    /// (<see cref="GuardAdminAsync"/>), which this does itself.
    /// </summary>
    public static Task<AdminError?> LetInAsync(IServiceProvider services, CurrentUser caller, int id, bool unlock, TimeProvider time, CancellationToken cancellationToken) =>
        GuardAdminAsync(services, caller, id, null, () => LetInNowAsync(services.GetRequiredService<HomePortDb>(), caller, id, unlock, time, cancellationToken), cancellationToken);

    private static async Task<AdminError?> LetInNowAsync(HomePortDb db, CurrentUser caller, int id, bool unlock, TimeProvider time, CancellationToken cancellationToken)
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

        if (!(unlock ? user.Locked : user.Disabled))
        {
            return null;
        }

        var changed = new List<string>();
        if (unlock)
        {
            user.Locked = false;
            changed.Add("locked");
            await EndSessionsAsync(db, user, time, changed, cancellationToken);
        }
        else if (await EnableAsync(db, user, time, changed, cancellationToken) is { } refused)
        {
            return refused;
        }

        AdminAudit.Add(db, caller, time, "user.update", AdminAudit.Describe("User", user.Id, user.Username, changed));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    // The one way an account is enabled by hand. They sign in again: what they had open may be from another level, or from
    // long ago. While HomePort follows SHIP it asks SHIP's saved copy first, and never leaves more than that gives. A level
    // only goes down here, for an account that didn't work, so the last Admin can't be lost by it.
    private static async Task<AdminError?> EnableAsync(HomePortDb db, User user, TimeProvider time, List<string> changed, CancellationToken cancellationToken)
    {
        var enable = (await Auth.ShipDirectory.ShipFollower.EnablesAsync(db, time, cancellationToken)).GetValueOrDefault(user.Id);
        if (enable?.Refusal is { } refusal)
        {
            return refusal;
        }

        user.Disabled = false;
        changed.Add("disabled");
        var byShip = await ForgetShipReasonAsync(db, user, cancellationToken);
        if (enable is not null && enable.Level != user.GroupId)
        {
            db.AuditLog.Add(AdminAudit.MappedGroup(user, user.GroupId, enable.Level, Auth.ShipDirectory.ShipMode.Label, time.GetUtcNow().UtcDateTime));
            user.GroupId = enable.Level;
        }

        await EndSessionsAsync(db, user, time, changed, cancellationToken);
        if (!byShip)
        {
            // As disabling does, for any that are left. When SHIP disabled them, their tokens were only paused.
            await RevokeTokensAsync(db, user, time, changed, cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// For locking, disabling and the way back, in the same save: whoever is shut out is signed out, and comes back by
    /// signing in again. On the way back for any that are left. Said once in <paramref name="changed"/>.
    /// </summary>
    public static async Task EndSessionsAsync(HomePortDb db, User user, TimeProvider time, List<string> changed, CancellationToken cancellationToken)
    {
        if (await UserRules.RevokeSessionsAsync(db, user.Id, time.GetUtcNow().UtcDateTime, cancellationToken) is > 0 and var ended)
        {
            changed.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ended} session(s) ended"));
        }
    }

    // For good: a token would otherwise work again once the account is enabled. Also the ones that have ended, since an end
    // can be moved or the clock can be wrong. Only those that still worked are counted, as for the sessions.
    private static async Task RevokeTokensAsync(HomePortDb db, User user, TimeProvider time, List<string> changed, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var tokens = db.ApiTokens.Where(t => t.UserId == user.Id && t.Revoked == null);
        var revoked = await tokens.CountAsync(t => t.Expires > now, cancellationToken);
        await tokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.Revoked, now), cancellationToken);
        if (revoked > 0)
        {
            changed.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{revoked} API token(s) revoked"));
        }
    }

    // From now on it's an Admin's choice, so following SHIP never undoes it for an old reason of its own. True when it was
    // SHIP that had disabled them.
    private static async Task<bool> ForgetShipReasonAsync(HomePortDb db, User user, CancellationToken cancellationToken)
    {
        var blocked = await db.ShipAccounts.Where(a => a.UserId == user.Id && a.BlockedReason != null).ToListAsync(cancellationToken);
        foreach (var followed in blocked)
        {
            followed.BlockedReason = null;
        }

        return blocked.Count > 0;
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
