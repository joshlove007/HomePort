using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.SelfService;

/// <summary>
/// Password reset by email and self-registration (settings section <c>signin.selfservice</c>, edited on
/// <c>/admin/recovery</c>; docs/spec/settings.md <c>disableRecoverPass</c>, <c>customForgotPassText</c>,
/// <c>hideRegistration</c>, <c>registrationPassword</c>). The registration password is the secret
/// <see cref="RegistrationPasswordSecret"/>.
/// </summary>
internal sealed class SelfServiceSettings : ReadableWhenDamaged
{
    public const string Section = "signin.selfservice";
    public const string RegistrationPasswordSecret = "signin.registrationPassword";

    public const string RegistrationOff = "off";
    public const string RegistrationOpen = "open";
    public const string RegistrationPassword = "password";

    public const int DefaultExpiryNoticeDays = 14;
    public const int MaxExpiryNoticeDays = 365;

    /// <summary>
    /// "Forgot password?" emails a reset link to local accounts (the inverse of <c>disableRecoverPass</c>). Only works
    /// once email is set up.
    /// </summary>
    public bool RecoveryEnabled { get; set; } = true;

    /// <summary>
    /// Admins and Co-Admins may reset their password by email too. Off by default: whoever reads an admin's mailbox
    /// would otherwise own HomePort (two-factor sign-in still applies).
    /// </summary>
    public bool RecoveryForAdmins { get; set; }

    /// <summary><c>customForgotPassText</c>: optional text on the reset page (plain text).</summary>
    public string RecoveryText { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="RegistrationOff"/> (the default), <see cref="RegistrationOpen"/> (anyone who can reach the sign-in
    /// page) or <see cref="RegistrationPassword"/> (people who know the registration password).
    /// </summary>
    public string Registration { get; set; } = RegistrationOff;

    /// <summary>The group new accounts join; null for the group marked as the default. Never Admin, Co-Admin or Guest.</summary>
    public int? RegistrationGroupId { get; set; }

    /// <summary>A new account only exists once its owner opened the link emailed to them. Needs email set up.</summary>
    public bool RegistrationVerifyEmail { get; set; } = true;

    /// <summary>
    /// <c>passwordPortal</c>: an outside page where directory accounts change or reset their password. The account page
    /// links to it, and the sign-in page and reset emails fall back to it when <c>loginResetUrl</c>/<c>loginRegisterUrl</c> are empty.
    /// </summary>
    public PasswordPortalSettings PasswordPortal { get; set => field = value ?? new(); } = new();

    /// <summary>
    /// <c>passwordExpiryNoticeDays</c>: the portal warns Active Directory accounts this many days before their password
    /// expires (<see cref="PasswordExpiry"/>). 0 turns the banner off.
    /// </summary>
    public int PasswordExpiryNoticeDays { get; set; } = DefaultExpiryNoticeDays;

    /// <summary>Properties other code (or a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public bool RegistrationOn => Registration is RegistrationOpen or RegistrationPassword;

    /// <summary>Groups people may register into: anything below Co-Admin except Guest (and the 998 "anyone signed in" level).</summary>
    public static bool IsAllowedGroup(int groupId) => groupId > GroupLevels.CoAdmin && groupId is not (GroupLevels.Guest or GroupLevels.AnySignedIn);

    protected override void BeStrict() =>
        RecoveryEnabled = false;

    protected override void StayStrict(IReadOnlySet<string> read, IReadOnlySet<string> lost)
    {
        // Without the group it was for, new people would join the default one.
        if (!RegistrationOn || lost.Contains(nameof(RegistrationGroupId)))
        {
            Registration = RegistrationOff;
        }
    }
}
