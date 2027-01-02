using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// The Local account (<see cref="User.IsLocalAccount"/>): the one Admin that gets in when SHIP can't be reached or is set
/// up wrong. An Admin makes it in the UI, or <c>admin local-account</c> does. It's only saved once its password and its
/// authenticator code are both there, so it never exists without two-factor sign-in, and nothing turns that off again.
/// </summary>
internal static class LocalAccount
{
    public const string SignInPath = "/signin/local";

    /// <summary>How the sessions it starts say they were signed in (<see cref="Session.Method"/>).</summary>
    public const string Method = "local-account";

    /// <summary>It signed in. Raises an alert every time.</summary>
    public const string UsedAction = "signin.local-account";

    /// <summary>Someone knew its password but not the code. Raises an alert.</summary>
    public const string WrongCodeAction = "signin.local-account-code";

    /// <summary>It got a new password, authenticator and recovery codes. Raises an alert.</summary>
    public const string RenewedAction = "user.local-account";

    /// <summary>Whoever was signed in with it changed its password on Account > Security. Raises an alert.</summary>
    public const string PasswordAction = "user.local-account-password";

    /// <summary>An Admin deleted it. Raises an alert.</summary>
    public const string DeletedAction = "user.local-account-delete";

    /// <summary>
    /// For everybody else its password and user name only change on its own page, which asks who's there and raises an alert.
    /// Signed in with it, its password also changes on Account > Security, with the current one and the same alert.
    /// </summary>
    public static readonly AdminError OnItsPage = new(StatusCodes.Status409Conflict,
        "This is the Local account, the emergency way in. Change or delete it on Admin > Single sign-on > Local account.");

    public const string KeepsTwoFactor =
        "The Local account always needs two-factor sign-in. To replace its authenticator, set it up again on Admin > Single sign-on > Local account.";

    public const string NoOtherSignIn = "The Local account only signs in at /signin/local, so it can't be linked to a directory or single sign-on.";

    private static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only Admins can set up the Local account.");

    /// <summary>The Local account, or null when there's none.</summary>
    public static Task<User?> FindAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Users.OrderBy(u => u.Id).FirstOrDefaultAsync(u => u.IsLocalAccount, cancellationToken);

    /// <summary>
    /// Makes the Local account, or gives the one there is a new password, authenticator and recovery codes and signs it
    /// out everywhere else. Runs in the caller's write transaction. <paramref name="code"/> is a current code for
    /// <paramref name="secret"/>, proving the authenticator has it; null from the command line, which shows the key only
    /// then. <paramref name="confirm"/> is what the Admin typed to confirm it's them. Returns the recovery codes.
    /// </summary>
    public static async Task<(IReadOnlyList<string>? RecoveryCodes, AdminError? Error)> SaveAsync(
        AdminCall call, string? username, string? password, string secret, string? code, string? confirm, CancellationToken cancellationToken)
    {
        var commandLine = call.Via.Kind == AdminVia.Cli;
        if (call.Caller.GroupId != GroupLevels.Admin || call.IsToken || call.Caller.IsScopedToken)
        {
            return (null, OnlyAdmins);
        }

        var db = call.Db;
        username = username?.Trim();
        if (UserRules.CheckPassword(password) is { } passwordError)
        {
            return (null, passwordError);
        }

        if (password!.Length < PasswordDialog.MinimumLength)
        {
            return (null, Invalid($"Use a password of at least {PasswordDialog.MinimumLength} characters."));
        }

        var existing = await FindAsync(db, cancellationToken);
        if (existing is not null && !UserRules.SameIdentifier(existing.Username, username))
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, $"There's already a Local account, \"{existing.Username}\". HomePort has only one."));
        }

        long? step = null;
        if (!commandLine && (step = Totp.Match(secret, code, call.Time.GetUtcNow(), null)) is null)
        {
            return (null, Invalid("That code didn't work. Check the time on your phone and try the next code."));
        }

        var user = existing;
        if (user is null)
        {
            (user, var error) = await UserRules.CreateAsync(db, username, password, null, emailRequired: false, call.Time, cancellationToken, localAccount: true);
            if (error is not null)
            {
                return (null, error);
            }

            user!.IsLocalAccount = true;
        }

        // Last, because it uses up the Admin's own code.
        if (!commandLine && await Oidc.SignInProof.RequireAsync(call, ConfirmGroup.People, confirm, "local-account-code", cancellationToken) is { } refused)
        {
            return (null, refused);
        }

        var recoveryCodes = Totp.NewRecoveryCodes();
        user.PasswordHash = UserRules.HashPassword(user, password);
        user.PasswordFromDirectory = false;
        user.TotpRecoveryCodes = Totp.HashRecoveryCodes(recoveryCodes);
        // The code just typed can't be used again to sign in.
        user.TotpLastStep = step;
        (user.GroupId, user.Disabled, user.Locked) = (GroupLevels.Admin, false, false);
        // No directory or provider may ever match it by name.
        (user.DirectorySignInDisabled, user.IdentifiersTrusted) = (true, false);
        user.RotateSecurityStamp();
        if (existing is null)
        {
            db.Users.Add(user);
        }

        await db.SaveChangesAsync(cancellationToken);
        await call.Services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), secret, cancellationToken);
        if (existing is null)
        {
            // ": Admin" is what the security alerts read to report a new Admin (AuditAlerts).
            AdminAudit.Add(call, "user.create", $"{AdminAudit.Describe("User", user.Id, user.Username)}: Admin, the Local account");
        }
        else
        {
            AdminAudit.Add(call, RenewedAction, $"{AdminAudit.Describe("User", user.Id, user.Username)}: new password, authenticator and recovery codes");
        }

        await db.SaveChangesAsync(cancellationToken);
        if (existing is not null)
        {
            await UserRules.RevokeSessionsAfterPasswordChangeAsync(db, call.Caller, user.Id, call.Now, cancellationToken);
        }

        return (recoveryCodes, null);
    }

    /// <summary>Gives it new recovery codes and nothing else, once the Admin confirmed it's them. Runs in the caller's write transaction.</summary>
    public static async Task<(IReadOnlyList<string>? RecoveryCodes, AdminError? Error)> RenewCodesAsync(AdminCall call, string? confirm, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin || call.IsToken || call.Caller.IsScopedToken)
        {
            return (null, OnlyAdmins);
        }

        if (await FindAsync(call.Db, cancellationToken) is not { } user ||
            !await call.Services.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken))
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "Set up the Local account first."));
        }

        if (await Oidc.SignInProof.RequireAsync(call, ConfirmGroup.People, confirm, "local-account-code", cancellationToken, ConfirmNeed.NoRecoveryCode) is { } refused)
        {
            return (null, refused);
        }

        return (await RecoveryCodes.RenewAsync(call.Services, call.Caller, user, cancellationToken), null);
    }

    /// <summary>Deletes it, with everything that's only its own, once the Admin confirmed it's them. Runs in the caller's write transaction.</summary>
    public static async Task<AdminError?> DeleteAsync(AdminCall call, string? confirm, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin || call.IsToken || call.Caller.IsScopedToken)
        {
            return OnlyAdmins;
        }

        if (await FindAsync(call.Db, cancellationToken) is not { } user)
        {
            return null;
        }

        if (await UserRules.CheckDeleteAsync(call.Db, call.Caller, user, cancellationToken, onItsPage: true) is { } refused)
        {
            return refused;
        }

        if (await Oidc.SignInProof.RequireAsync(call, ConfirmGroup.People, confirm, "local-account-code", cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        await UserRules.DeleteAsync(call.Db, user, cancellationToken);
        AdminAudit.Add(call, DeletedAction, AdminAudit.Describe("User", user.Id, user.Username));
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
