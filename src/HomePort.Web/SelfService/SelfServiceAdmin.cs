using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SelfService;

/// <summary>Saving the "Recovery &amp; sign-up" admin page. Only Admins: it decides who can get an account, and in which group.</summary>
internal static class SelfServiceAdmin
{
    public const string AdminOnly = "Only Admins can change password reset and registration settings.";
    public const int RecoveryTextLimit = 500;

    /// <summary>Saves the settings and the registration password (masked = unchanged, empty = removed); run inside the page's change scope.</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, SelfServiceSettings submitted, string? registrationPassword)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        submitted.RecoveryText = submitted.RecoveryText.Trim();
        if (submitted.RecoveryText.Length > RecoveryTextLimit)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"The reset page text can be at most {RecoveryTextLimit} characters.");
        }

        if (submitted.Registration is not (SelfServiceSettings.RegistrationOff or SelfServiceSettings.RegistrationOpen or SelfServiceSettings.RegistrationPassword))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose who can create an account.");
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (submitted.RegistrationGroupId is { } groupId &&
            (!SelfServiceSettings.IsAllowedGroup(groupId) || !await db.Groups.AnyAsync(g => g.Id == groupId)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "New accounts can't join that group. Choose one below Co-Admin.");
        }

        submitted.PasswordPortal.Normalize();
        if (submitted.PasswordPortal.Problem() is { } portalProblem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, portalProblem);
        }

        if (submitted.PasswordExpiryNoticeDays is < 0 or > SelfServiceSettings.MaxExpiryNoticeDays)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Warn between 0 (off) and {SelfServiceSettings.MaxExpiryNoticeDays} days before a password expires.");
        }

        var secrets = services.GetRequiredService<SecretStore>();
        if (!SecretStore.KeepsStored(registrationPassword) && registrationPassword.Length > PasswordSignIn.MaxPasswordLength)
        {
            // The form never accepts anything longer, so it could never be typed.
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"The registration password can be at most {PasswordSignIn.MaxPasswordLength} characters.");
        }

        var willHavePassword = SecretStore.KeepsStored(registrationPassword)
            ? await secrets.ExistsAsync(SelfServiceSettings.RegistrationPasswordSecret)
            : registrationPassword.Length > 0;
        if (submitted.Registration == SelfServiceSettings.RegistrationPassword && !willHavePassword)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter the registration password people will need.");
        }

        await services.GetRequiredService<SettingsStore>().SaveAsync(SelfServiceSettings.Section, submitted);
        await secrets.ApplyAsync(SelfServiceSettings.RegistrationPasswordSecret, registrationPassword);
        var portal = PasswordPortalSettings.ParseBase(submitted.PasswordPortal.Url) is { } portalUrl ? $"password portal {portalUrl.Authority}" : "no password portal";
        var expiry = submitted.PasswordExpiryNoticeDays > 0 ? $"expiry notice {submitted.PasswordExpiryNoticeDays.ToString(System.Globalization.CultureInfo.InvariantCulture)} days" : "expiry notice off";
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "signin.selfservice.update",
            $"Recovery {(submitted.RecoveryEnabled ? "on" : "off")}{(submitted.RecoveryForAdmins ? " (admins too)" : string.Empty)}; registration {submitted.Registration}; {portal}; {expiry}" +
            (SecretStore.KeepsStored(registrationPassword) ? string.Empty : "; registration password changed"));
        await db.SaveChangesAsync();
        return null;
    }
}
