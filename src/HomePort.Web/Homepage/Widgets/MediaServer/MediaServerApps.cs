using HomePort.Web.Homepage.Widgets.Emby;
using HomePort.Web.Homepage.Widgets.Jellyfin;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>The media server widgets by type, for the shared components (which take the type: their parameters are public).</summary>
internal static class MediaServerApps
{
    public static MediaServerApp Find(string type) => type switch
    {
        JellyfinWidget.Type => JellyfinWidget.App,
        EmbyWidget.Type => EmbyWidget.App,
        _ => throw new InvalidOperationException($"No media server widget '{type}'."),
    };
}
