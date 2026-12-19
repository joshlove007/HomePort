namespace HomePort.Import;

// The keys of the rTorrent, uTorrent and JDownloader widgets, spread into the lists in SettingsMap.cs. Methods, not
// fields: static fields in partial files initialise in an unspecified order. uTorrentToken and uTorrentCookie are
// Organizr's cached session, which HomePort keeps in memory instead, so they stay in the unmapped bag.
public static partial class SettingsMap
{
    private static SettingRule[] MoreDownloaderSettings() =>
    [
        new("homepage.rtorrent", "url", "rTorrentURL", Text, ""),
        new("homepage.rtorrent", "urlOverride", "rTorrentURLOverride", Text, ""),
        new("homepage.rtorrent", "username", "rTorrentUsername", Text, ""),
        new("homepage.rtorrent", "hideSeeding", "rTorrentHideSeeding", Flag, false),
        new("homepage.rtorrent", "hideCompleted", "rTorrentHideCompleted", Flag, false),
        new("homepage.rtorrent", "sortOrder", "rTorrentSortOrder", Text, "datea"),
        new("homepage.rtorrent", "reverseSorting", "rTorrentReverseSorting", Flag, false),
        new("homepage.rtorrent", "combine", "rTorrentCombine", Flag, false),
        new("homepage.rtorrent", "ignoreLabel", "rTorrentIgnoreLabel", Text, ""),
        new("homepage.rtorrent", "disableCertCheck", "rTorrentDisableCertCheck", Flag, false),
        new("homepage.rtorrent", "useCustomCertificate", "rTorrentUseCustomCertificate", Flag, false),
        new("homepage.rtorrent", "limit", "rTorrentLimit", Number, 200),
        new("homepage.rtorrent", "refreshMs", "rTorrentRefresh", Number, 60000),

        new("homepage.utorrent", "url", "uTorrentURL", Text, ""),
        new("homepage.utorrent", "username", "uTorrentUsername", Text, ""),
        new("homepage.utorrent", "hideSeeding", "uTorrentHideSeeding", Flag, false),
        new("homepage.utorrent", "hideCompleted", "uTorrentHideCompleted", Flag, false),
        new("homepage.utorrent", "combine", "uTorrentCombine", Flag, false),
        new("homepage.utorrent", "disableCertCheck", "uTorrentDisableCertCheck", Flag, false),
        new("homepage.utorrent", "useCustomCertificate", "uTorrentUseCustomCertificate", Flag, false),
        new("homepage.utorrent", "refreshMs", "uTorrentRefresh", Number, 60000),

        new("homepage.jdownloader", "url", "jdownloaderURL", Text, ""),
        new("homepage.jdownloader", "username", "jdownloaderUsername", Text, ""),
        new("homepage.jdownloader", "combine", "jdownloaderCombine", Flag, false),
        new("homepage.jdownloader", "disableCertCheck", "jdownloaderDisableCertCheck", Flag, false),
        new("homepage.jdownloader", "useCustomCertificate", "jdownloaderUseCustomCertificate", Flag, false),
        new("homepage.jdownloader", "refreshMs", "jdownloaderRefresh", Number, 60000),
    ];

    private static SecretRule[] MoreDownloaderSecrets() =>
    [
        new("homepage.rtorrent.password", "rTorrentPassword"),
        new("homepage.utorrent.password", "uTorrentPassword"),
        new("homepage.jdownloader.password", "jdownloaderPassword"),
    ];

    private static WidgetRule[] MoreDownloaderWidgets() =>
    [
        new("rtorrent", "homepagerTorrentEnabled", "homepagerTorrentAuth", new OrderKey("homepageOrderrTorrent", 15)),
        new("jdownloader", "homepageJdownloaderEnabled", "homepageJdownloaderAuth", new OrderKey("homepageOrderjdownloader", 18)),
        new("utorrent", "homepageuTorrentEnabled", "homepageuTorrentAuth", new OrderKey("homepageOrderuTorrent", 38)),
    ];
}
