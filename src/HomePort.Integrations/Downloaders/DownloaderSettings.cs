namespace HomePort.Integrations.Downloaders;

/// <summary>
/// What every download client widget's settings have (SABnzbd, NZBGet, Transmission, Deluge, rTorrent, uTorrent,
/// JDownloader): where the app is, how its certificate is checked, how often the card refreshes and whether it's titled
/// "Downloaders". Each app's class adds its own options; credentials are secrets, never stored here.
/// </summary>
public abstract class DownloaderSettings
{
    public string Url { get; set; } = string.Empty;

    /// <summary>Show the list in one "Downloaders" card with other download clients.</summary>
    public bool Combine { get; set; }

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public const int DefaultRefreshMs = 60_000;

    public const int MaxEndpointLength = 2000;

    public int RefreshMs { get; set; } = DefaultRefreshMs;

    /// <summary>
    /// Where the app is and how to reach it; null when the URL is empty or not a usable http(s) URL. Requests get the
    /// shared fixed timeout (<see cref="IntegrationHttp.DefaultTimeout"/>).
    /// </summary>
    public virtual IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);

    /// <summary>Whether an address is set at all (usable or not): what Organizr's "not empty" check asks of the URL.</summary>
    public virtual bool HasAddress() => !string.IsNullOrWhiteSpace(Url);

    /// <summary>
    /// Where the credential is sent, as comparable text: the address the client actually calls (normalized), or the
    /// address as typed when it isn't usable. A stored credential may only stay while this stays the same.
    /// </summary>
    public virtual string CredentialTarget() => Server()?.BaseUri.AbsoluteUri ?? (Url ?? string.Empty).Trim();

    /// <summary>The most queue entries listed once the card's filters applied (rTorrent's limit); null lists them all.</summary>
    public virtual int? ListLimit() => null;

    /// <summary>
    /// A full http(s) endpoint (rTorrent's XML-RPC address, JDownloader's bridge): path, trailing slash and query kept as
    /// typed, <c>http://</c> added when there's no scheme; no fragment, no user info. Null when it isn't one.
    /// </summary>
    public static Uri? ParseEndpoint(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length is 0 or > MaxEndpointLength || trimmed.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;
    }
}

/// <summary>The options of the torrent clients (Transmission, Deluge, rTorrent, uTorrent).</summary>
public abstract class TorrentClientSettings : DownloaderSettings
{
    /// <summary>Leave out torrents that are seeding.</summary>
    public bool HideSeeding { get; set; }

    /// <summary>Leave out finished torrents that are stopped or paused.</summary>
    public bool HideCompleted { get; set; }
}
