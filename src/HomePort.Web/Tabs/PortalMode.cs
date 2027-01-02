using System.Text.Json.Nodes;
using HomePort.Data;

namespace HomePort.Web.Tabs;

/// <summary>
/// The full portal, or the front door only (<c>portal.mode</c>, docs/deploy.md "Front door only"). The front door keeps
/// sign-in, the gate, forward auth and docked apps, and hides the homepage, its widgets, announcements and ordinary
/// tabs. Nothing is deleted, so switching back to the full portal brings everything back as it was.
/// </summary>
internal static class PortalMode
{
    public const string Full = "full";

    public const string FrontDoor = "front-door";

    /// <summary>The mode for <paramref name="value"/> in any case, or null when it's neither.</summary>
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Full => Full,
        FrontDoor => FrontDoor,
        _ => null,
    };

    public static async Task<bool> IsFrontDoorAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        (await settings.GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken)).IsFrontDoor;

    /// <summary>Saves <paramref name="mode"/> (one <see cref="Parse"/> accepted), keeping the rest of the section as stored.</summary>
    public static async Task SaveAsync(SettingsStore settings, string mode, CancellationToken cancellationToken)
    {
        // The mode may be just what can't be read, and its page repairs the whole section.
        if ((await settings.GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken)).Damaged)
        {
            throw new DamagedSettingsException("The stored portal settings can't be read.");
        }

        var stored = await settings.GetAsync<Dictionary<string, JsonNode?>>(PortalSettings.Section, cancellationToken);
        stored["mode"] = mode;
        await settings.SaveAsync(PortalSettings.Section, stored, cancellationToken);
    }

    /// <summary>The audit entry's words for a change from <paramref name="before"/> to <paramref name="after"/>.</summary>
    public static string AuditText(string before, string after) => $"Portal mode: {before} -> {after}";
}
