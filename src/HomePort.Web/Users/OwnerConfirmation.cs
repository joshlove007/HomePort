using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Users;

/// <summary>
/// The signed-in person giving their password again before a sensitive change to their own account. Checked exactly as a
/// password sign-in checks it (HomePort's password or the directory's, the same lockout and audit of failures).
/// Accounts without a password (single sign-on only) can't confirm, so an admin makes such changes for them.
/// </summary>
internal static class OwnerConfirmation
{
    /// <summary>The <see cref="AdminError.Code"/> when the password itself was missing or wrong, not when it couldn't be checked.</summary>
    public const string PasswordRefused = "account.password-refused";

    /// <summary>The <see cref="AdminError.Code"/> when only the directory can check the password and it doesn't answer.</summary>
    public const string DirectoryDown = "account.directory-down";

    /// <summary>
    /// The security stamp the password was checked under, which must still hold when saving; else why not.
    /// <paramref name="missing"/> is what to say when no password was given.
    /// </summary>
    public static async Task<(string? Stamp, AdminError? Error)> CheckAsync(HttpContext http, User user, string? password, string missing)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        if (await Auth.ShipDirectory.ShipMode.FollowsAsync(services.GetRequiredService<HomePortDb>(), user, cancellationToken))
        {
            return Refused("You sign in with SHIP, so there's no HomePort password to confirm this with. Ask an admin to make the change.");
        }

        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (await PasswordChange.OfferAsync(services.GetRequiredService<HomePortDb>(), user, ldap, cancellationToken) == PasswordChangeOffer.NoPassword)
        {
            return Refused("Your account has no password to confirm this with. Ask an admin to make the change.");
        }

        if (string.IsNullOrEmpty(password))
        {
            return Refused(missing, PasswordRefused);
        }

        var signIn = services.GetRequiredService<PasswordSignIn>();
        var check = await signIn.CheckPasswordAsync(http, await signIn.GetSettingsAsync(cancellationToken), user.Username, password, cancellationToken, signedInAs: user.Id);
        if (check.Status == SignInStatus.LockedOut)
        {
            return Refused("Too many wrong passwords. Please wait a minute and try again.");
        }

        if (check.DirectoryDown)
        {
            return Refused("The directory doesn't answer, so your password can't be checked. Nothing was changed. Try again when it's back.", DirectoryDown);
        }

        if (check.Status != SignInStatus.Success && await signIn.SettingsUnreadableAsync(cancellationToken))
        {
            return Refused(PasswordSignIn.SettingsUnreadable);
        }

        if (check is not { Status: SignInStatus.Success, User: { } checkedUser } || checkedUser.Id != user.Id)
        {
            return Refused("Your current password isn't right. Nothing was changed.", PasswordRefused);
        }

        services.GetRequiredService<SignInThrottle>().RecordSuccess(SignInThrottle.AccountKey(user.Id));
        return (check.Stamp ?? checkedUser.SecurityStamp, null);
    }

    private static (string?, AdminError?) Refused(string message, string? code = null) =>
        (null, new AdminError(StatusCodes.Status403Forbidden, message, Code: code));
}
