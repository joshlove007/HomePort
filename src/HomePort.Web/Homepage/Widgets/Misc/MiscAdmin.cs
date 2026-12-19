using HomePort.Data;
using HomePort.Integrations.YouTube;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// What the YouTube settings page does: Organizr's Misc homepage settings only hold the YouTube key, an admin's to set,
/// and HomePort adds how many searches may reach YouTube a day.
/// </summary>
internal static class MiscAdmin
{
    public const int MaxKeyLength = 200;

    /// <summary>Saves the daily limit and the key (<c>***Secure***</c> or null keeps it, empty removes it), and audits what changed.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, string? apiKey, int dailySearches,
        CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only admins can change the YouTube settings.");
        }

        var key = apiKey?.Trim();
        if (!SecretStore.KeepsStored(key) && key!.Length > MaxKeyLength)
        {
            return AdminError.Invalid("YouTube API key");
        }

        if (dailySearches is < 0 or > YouTubeSettings.MaxDailySearches)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Allow 0 to {YouTubeSettings.MaxDailySearches:N0} searches a day.");
        }

        var changed = new List<string>();
        var stored = await settings.GetAsync<YouTubeSettings>(YouTubeSettings.Section, cancellationToken);
        if (stored.DailySearches != dailySearches)
        {
            await settings.SaveAsync(YouTubeSettings.Section, new YouTubeSettings { DailySearches = dailySearches }, cancellationToken);
            changed.Add("daily searches");
        }

        if (!SecretStore.KeepsStored(key))
        {
            await secrets.ApplyAsync(YouTubeClient.ApiKeySecret, key, cancellationToken);
            changed.Add(key!.Length == 0 ? "API key removed" : "API key");
        }

        if (changed.Count > 0)
        {
            AdminAudit.Add(db, caller, time, "homepage.update", "YouTube: " + string.Join(", ", changed));
            await db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }
}
