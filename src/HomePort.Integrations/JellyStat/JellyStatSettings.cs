namespace HomePort.Integrations.JellyStat;

/// <summary>
/// The JellyStat widget's settings, section <c>homepage.jellystat</c> (docs/import.md). The API key is a secret,
/// <see cref="ApiKeySecret"/>, never stored here. HomePort's server calls <see cref="InternalUrl"/> when it's set, else
/// <see cref="Url"/>; browsers only ever see <see cref="Url"/> (the iframe).
/// </summary>
public sealed class JellyStatSettings
{
    public const string Section = "homepage.jellystat";

    public const string ApiKeySecret = "homepage.jellystat.apiKey";

    public const string Native = "native";

    public const string Iframe = "iframe";

    public const int MaxDays = 3650;

    public const int MaxListItems = 50;

    /// <summary>JellyStat's address as people open it (<c>jellyStatURL</c>); also the server's when there's no internal one.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The address HomePort's server uses instead, inside the network (<c>jellyStatInternalURL</c>).</summary>
    public string InternalUrl { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary><see cref="Native"/> (HomePort's own lists) or <see cref="Iframe"/> (JellyStat's own page inside the card).</summary>
    public string DisplayMode { get; set; } = Native;

    /// <summary>The period the statistics cover, in days.</summary>
    public int Days { get; set; } = 30;

    public bool ShowLibraries { get; set; } = true;

    public bool ShowUsers { get; set; } = true;

    public bool ShowMostWatched { get; set; } = true;

    public bool ShowRecentActivity { get; set; } = true;

    /// <summary>How many libraries, people and plays the lists show.</summary>
    public int MaxItems { get; set; } = 10;

    public bool ShowMostWatchedMovies { get; set; } = true;

    public bool ShowMostWatchedShows { get; set; } = true;

    public bool ShowMostListenedMusic { get; set; } = true;

    /// <summary>How many titles each most-watched list shows (JellyStat itself gives at most five).</summary>
    public int MostWatchedCount { get; set; } = 10;

    public int IframeHeight { get; set; } = 800;

    public bool IframeScrolling { get; set; } = true;

    public int RefreshMs { get; set; } = 300_000;

    public bool IsIframe => string.Equals(DisplayMode, Iframe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where HomePort's server calls JellyStat: the internal URL when there is one. Null when it isn't usable.</summary>
    public IntegrationServer? Server() =>
        IntegrationServer.Create(string.IsNullOrWhiteSpace(InternalUrl) ? Url : InternalUrl, DisableCertCheck, UseCustomCertificate);
}
