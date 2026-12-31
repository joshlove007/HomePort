using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// Settings that start differently on a new install than on one that was there before the setting was. The setting's
/// class keeps the old behavior for a missing value, and a new install gets its own value written here, once.
/// </summary>
internal static class NewInstallDefaults
{
    /// <summary>The profile picture settings (<c>AvatarSettings.Section</c> in HomePort.Web).</summary>
    internal const string AvatarsSection = "avatars";

    internal const string Gravatar = "gravatar";

    /// <summary>
    /// Turns Gravatar off when nobody has an account yet and the switch was never saved. Every install in use has an
    /// account, so one that's updated, or restored from an older backup, keeps its pictures. A later import only adds
    /// the settings it brings, and this isn't one of them.
    /// </summary>
    public static async Task ApplyAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (await db.Users.AnyAsync(cancellationToken))
        {
            return;
        }

        var row = await db.Settings.FirstOrDefaultAsync(setting => setting.Name == AvatarsSection, cancellationToken);
        if (Section(row?.Json) is not { } section || section.ContainsKey(Gravatar))
        {
            return;
        }

        section[Gravatar] = false;
        if (row is null)
        {
            row = new SettingsSection { Name = AvatarsSection, Json = string.Empty };
            db.Settings.Add(row);
        }

        (row.Json, row.Updated) = (section.ToJsonString(), time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);
    }

    // Null for JSON that can't be read, which is left alone.
    private static JsonObject? Section(string? json)
    {
        try
        {
            return json is null ? [] : JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
