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

    /// <summary>The category of a widget type; a queue goes with the downloads, its app's calendar with the media.</summary>
    public static string Of(string type) => type.ToLowerInvariant() switch
    {
        "plex" or "emby" or "jellyfin" or "tautulli" or "ombi" or "overseerr" or "sonarr" or "radarr" or "lidarr" => Media,
        "qbittorrent" or "deluge" or "transmission" or "sabnzbd" or "nzbget" or "jackett" or "prowlarr" => Downloads,
        var queue when queue.EndsWith("queue", StringComparison.Ordinal) => Downloads,
        "pihole" or "adguard" or "unifi" or "speedtest" => Network,
        "netdata" or "uptimekuma" or "healthchecks" or "octoprint" => Monitoring,
        _ => Other,
    };
}
