using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Integrations.MediaServer;

/// <summary>
/// What the Jellyfin and Emby homepage widgets have in common: their two blocks (now playing, recently added), each with
/// its own switch and group, and how links are built. Property names are the contract the importer writes
/// (docs/import.md). Refresh intervals, the recently added limit, the artwork size and whose names are shown are
/// Organizr keys shared with Plex, so they're read from <c>homepage.plex</c>.
/// </summary>
public abstract class MediaServerWidgetSettings
{
    public bool Streams { get; set; }

    public int StreamsGroupId { get; set; } = 1;

    public bool Recent { get; set; }

    public int RecentGroupId { get; set; } = 1;

    /// <summary>A link template with <c>{id}</c> and <c>{serverId}</c>; empty (or unusable) means HomePort's own link.</summary>
    public string Link { get; set; } = string.Empty;

    /// <summary>The address people open the app at, for links (<c>&lt;tabUrl&gt;/web/index.html#...</c>).</summary>
    public string TabUrl { get; set; } = string.Empty;

    public string TabName { get; set; } = string.Empty;

    /// <summary>
    /// The account whose libraries recently added, item details and artwork come from (HomePort only, not an Organizr
    /// key). Empty means the first enabled administrator. Choose an account with fewer libraries to keep some off the
    /// homepage.
    /// </summary>
    public string LibraryUser { get; set; } = string.Empty;

    /// <summary>
    /// Keys this class doesn't know, such as the card's own refresh interval (<c>refreshMs</c>) set on the admin pages,
    /// so saving the settings page writes them back as they were.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
