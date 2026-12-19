using HomePort.Data;
using HomePort.Integrations.YouTube;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>What the Misc settings page does: Organizr's Misc homepage settings only hold the YouTube key, an admin's to set.</summary>
internal static class MiscAdmin
{
    public const int MaxKeyLength = 200;

    /// <summary>Saves the YouTube key (<c>***Secure***</c> or null keeps it, empty removes it) and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(HomePortDb db, SecretStore secrets, TimeProvider time, CurrentUser caller, string? apiKey, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only admins can change the YouTube key.");
        }

        var key = apiKey?.Trim();
        if (SecretStore.KeepsStored(key))
        {
            return null;
        }

        if (key!.Length > MaxKeyLength)
        {
            return AdminError.Invalid("YouTube API key");
        }

        await secrets.ApplyAsync(YouTubeClient.ApiKeySecret, key, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", key.Length == 0 ? "YouTube API key removed" : "YouTube API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }
}
