using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Profile picture sync (settings section <c>avatars</c>, docs/import.md; docs/spec/auth-and-sso.md §8). No secrets:
/// directory photos are read with the LDAP lookup account, whose password belongs to the <c>ldap</c> section.
/// </summary>
internal sealed class AvatarSettings
{
    public const string Section = "avatars";

    public const string DefaultSchedule = "30 3 * * *";

    /// <summary><c>syncUserAvatars</c>: copy pictures from the identity provider or directory at sign-in.</summary>
    public bool Sync { get; set; } = true;

    /// <summary><c>syncUserAvatarsOverwrite</c>: synced pictures replace hand-picked ones too.</summary>
    public bool Overwrite { get; set; }

    /// <summary><c>syncUserAvatarsFromDirectory</c>: use the directory photo when a single sign-on provider gives none.</summary>
    public bool FromDirectory { get; set; } = true;

    /// <summary><c>avatarSyncCronEnabled</c>: re-read everyone's directory photo on <see cref="CronSchedule"/>.</summary>
    public bool CronEnabled { get; set; }

    /// <summary><c>avatarSyncCronSchedule</c>: five-field cron expression, in the server's time zone.</summary>
    public string CronSchedule { get; set; } = DefaultSchedule;

    /// <summary>
    /// Show people's pictures from gravatar.com (<see cref="Users.Avatars.Gravatar"/>). On when it was never saved, as it
    /// always was; a new install starts with it saved as off (<c>NewInstallDefaults</c> in HomePort.Data).
    /// </summary>
    public bool Gravatar { get; set; } = true;

    /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }
}
