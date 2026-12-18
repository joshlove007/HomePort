using HomePort.Data;
using HomePort.Integrations.MediaServer;
using HomePort.Integrations.Plex;
using HomePort.Web.Homepage.Widgets.Plex;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>The Jellyfin and Emby cards' blocks, each with its own switch and group.</summary>
internal enum MediaBlock
{
    Streams,
    Recent,
}

/// <summary>Who may see which block, and whose names and addresses (as for Plex: Organizr's "show names" keys are shared).</summary>
internal static class MediaAccess
{
    public static HomepageGateRule Rule(MediaServerApp app, MediaServerWidgetSettings settings, MediaBlock block) => block switch
    {
        MediaBlock.Streams => new(app.StreamsKey, settings.Streams, settings.StreamsGroupId),
        _ => new(app.RecentKey, settings.Recent, settings.RecentGroupId),
    };

    public static bool Allows(MediaServerApp app, MediaServerWidgetSettings settings, MediaBlock block, int callerGroupId) =>
        Rule(app, settings, block) is { Enabled: true } rule && GroupLevels.Allows(callerGroupId, rule.GroupId);

    /// <summary>True when the caller may see at least one block (item details and artwork are only for them).</summary>
    public static bool AllowsAny(MediaServerApp app, MediaServerWidgetSettings settings, int callerGroupId) =>
        Enum.GetValues<MediaBlock>().Any(block => Allows(app, settings, block, callerGroupId));

    /// <summary>What <paramref name="callerGroupId"/> may see and how items are shown, with the keys shared with Plex.</summary>
    public static MediaView ViewFor(MediaServerApp app, MediaServerWidgetSettings settings, PlexSettings shared, MediaConnection connection, int callerGroupId) =>
        new(app, settings, connection.BrowserBase, Math.Clamp(shared.CacheImageSize, 1, 3),
            PlexAccess.ShowUser(shared, callerGroupId), PlexAccess.ShowAddress(shared, callerGroupId));
}

/// <summary>What the caller may see and how links and images are built, for <see cref="MediaItems.From"/>.</summary>
/// <param name="BrowserBase">Where people open the app when no tab URL or link template says otherwise.</param>
/// <param name="ImageScale">Artwork is fetched at this multiple of the display size.</param>
/// <param name="ShowUser">Whether user names are filled in.</param>
/// <param name="ShowAddress">Whether players' IP addresses are filled in.</param>
internal sealed record MediaView(MediaServerApp App, MediaServerWidgetSettings Settings, Uri? BrowserBase, int ImageScale, bool ShowUser, bool ShowAddress);
