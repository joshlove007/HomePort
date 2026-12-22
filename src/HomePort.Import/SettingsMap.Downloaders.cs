using System.Text.Json.Nodes;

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

    /// <summary>
    /// Turns Organizr's two other ways of naming rTorrent's XML-RPC address into HomePort's full <c>urlOverride</c>, so
    /// the import keeps calling the same address: an <c>rTorrentURL</c> ending in <c>.php</c> (ruTorrent's httprpc
    /// plugin), which Organizr calls as it is, and an <c>rTorrentURLOverride</c> that is only a path, which Organizr adds
    /// to the URL. Returns a warning when the address can't be worked out, else null; the values are never in it.
    /// </summary>
    internal static string? MapRTorrentEndpoint(JsonObject section)
    {
        var url = RTorrentText(section["url"]).Trim();
        var urlOverride = RTorrentText(section["urlOverride"]).Trim();
        if (urlOverride.StartsWith('/'))
        {
            var combined = url.TrimEnd('/') + urlOverride;
            if (url.Length == 0 || !IsEndpoint(combined))
            {
                return "rTorrentURLOverride is a path, but it and rTorrentURL don't make a usable address. Set the XML-RPC address on the rTorrent settings page.";
            }

            section["urlOverride"] = combined;
        }
        else if (urlOverride.Length == 0 && UrlPath(url).EndsWith(".php", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsEndpoint(url))
            {
                return "rTorrentURL points at a .php page, but isn't a usable address. Set the XML-RPC address on the rTorrent settings page.";
            }

            section["urlOverride"] = url;
        }

        return null;
    }

    private static string RTorrentText(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    /// <summary>The path of a URL as typed (scheme optional), without its query.</summary>
    private static string UrlPath(string url)
    {
        var rest = url.Contains("://", StringComparison.Ordinal) ? url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..] : url;
        var path = rest.IndexOf('/') is >= 0 and var slash ? rest[slash..] : string.Empty;
        return path.Split('?', '#')[0];
    }

    /// <summary>What HomePort takes as a full XML-RPC address: http(s), a host, no user info, no fragment, no spaces.</summary>
    private static bool IsEndpoint(string text)
    {
        if (text.Length is 0 or > 2000 || text.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var absolute = text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text;
        return Uri.TryCreate(absolute, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
    }
}
