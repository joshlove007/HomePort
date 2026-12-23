using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Components.Admin;

/// <summary>The category chips of the widget gallery on Admin > Portal > Homepage.</summary>
internal static class WidgetCategories
{
    public const string Media = "Media";
    public const string Downloads = "Downloads";
    public const string Network = "Network";
    public const string Monitoring = "Monitoring";
    public const string Other = "Other";

    public static IReadOnlyList<string> All { get; } = [Media, Downloads, Network, Monitoring, Other];


    /// <summary>
    /// The category of a widget. Every download client widget (<see cref="DownloaderWidget"/>) is a download, so a new
    /// one lands there by itself; a queue goes with the downloads, its app's calendar with the media.
    /// </summary>
    public static string Of(HomepageWidgetInfo? widget, string type) =>
        widget is not null && typeof(DownloaderWidget).IsAssignableFrom(widget.Component) ? Downloads : Of(type);

    public static string Of(string type) => type.ToLowerInvariant() switch
    {
        "plex" or "emby" or "jellyfin" or "tautulli" or "ombi" or "overseerr" or "sonarr" or "radarr" or "lidarr" => Media,
        "calendar" or "couchpotato" or "sickrage" or "trakt" or "jellystat" or "embylivetvtracker" or "immich" => Media,
        "qbittorrent" or "deluge" or "transmission" or "sabnzbd" or "nzbget" or "jackett" or "prowlarr" => Downloads,
        var queue when queue.EndsWith("queue", StringComparison.Ordinal) => Downloads,
        "pihole" or "adguard" or "unifi" or "speedtest" => Network,
        "netdata" or "uptimekuma" or "healthchecks" or "octoprint" or "monitorr" or "prompage" or "ship" => Monitoring,
        "homeassistant" or "nextcloud" or "vaultwarden" => Monitoring,
        _ => Other,
    };
}
