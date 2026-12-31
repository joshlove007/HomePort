using System.Text.Json;
using HomePort.Data;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Whether Gravatar pictures are used (<see cref="AvatarSettings.Gravatar"/>). New accounts get their Gravatar address
/// stored either way; while the switch is off it's left out wherever a picture goes out, so no browser asks
/// gravatar.com, and turning it on again brings the pictures back.
/// </summary>
internal static class Gravatar
{
    public static async Task<bool> IsOnAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return (await settings.GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken)).Gravatar;
        }
        catch (JsonException)
        {
            // Damaged settings don't say it's on.
            return false;
        }
    }

    /// <summary><paramref name="image"/> as it may go out: null for a Gravatar address while the switch is off.</summary>
    public static string? Visible(string? image, bool gravatar) =>
        !gravatar && image is not null && AvatarRules.IsGravatar(image) ? null : image;

    /// <summary>The same, reading the switch only when the picture is one it's about.</summary>
    public static async Task<string?> VisibleAsync(SettingsStore settings, string? image, CancellationToken cancellationToken) =>
        image is not null && AvatarRules.IsGravatar(image) && !await IsOnAsync(settings, cancellationToken) ? null : image;
}
