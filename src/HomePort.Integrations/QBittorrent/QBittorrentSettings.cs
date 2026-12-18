namespace HomePort.Integrations.QBittorrent;

/// <summary>
/// The qBittorrent widget's settings, section <c>homepage.qbittorrent</c> (names and defaults are the importer's
/// contract in docs/import.md). The Web UI password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class QBittorrentSettings
{
    public const string Section = "homepage.qbittorrent";

    public const string PasswordSecret = "homepage.qbittorrent.password";

    /// <summary>The legacy Web API (qBittorrent before 4.1): <c>/login</c> and <c>/query/...</c>.</summary>
    public const string LegacyApi = "1";

    /// <summary>The Web API v2 (qBittorrent 4.1 and later): <c>/api/v2/...</c>.</summary>
    public const string CurrentApi = "2";

    public string Url { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    /// <summary>Leave out torrents that are seeding (<c>uploading</c>, <c>stalledUP</c>, <c>queuedUP</c>).</summary>
    public bool HideSeeding { get; set; }

    /// <summary>Leave out finished, paused torrents (<c>pausedUP</c>, called <c>stoppedUP</c> since qBittorrent 5).</summary>
    public bool HideCompleted { get; set; }

    /// <summary>The torrent field qBittorrent sorts by (<c>eta</c>, <c>name</c>, <c>progress</c>, ...).</summary>
    public string SortOrder { get; set; } = "eta";

    public bool ReverseSorting { get; set; }

    /// <summary>Show the list in one "Downloaders" card with other download clients.</summary>
    public bool Combine { get; set; }

    /// <summary><see cref="LegacyApi"/> or <see cref="CurrentApi"/>; anything else counts as the legacy API.</summary>
    public string ApiVersion { get; set; } = LegacyApi;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>Organizr's API pass-through (<c>/api/v2/socks/qbittorrent/...</c>). Kept for later; HomePort has no pass-through yet.</summary>
    public bool SocksEnabled { get; set; }

    public int SocksGroupId { get; set; } = 999;

    /// <summary>A method, not a property, so it isn't written into the settings JSON.</summary>
    public bool UsesCurrentApi() => string.Equals(ApiVersion?.Trim(), CurrentApi, StringComparison.Ordinal);

    /// <summary>
    /// Where qBittorrent is and how to reach it; null when the URL is empty or not a usable http(s) URL. Requests get the
    /// shared fixed timeout (<see cref="IntegrationHttp.DefaultTimeout"/>), not one derived from the refresh interval.
    /// </summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
