namespace HomePort.Integrations.Tautulli;

/// <summary>
/// The Tautulli widget's settings, section <c>homepage.tautulli</c> (names and defaults are the importer's contract in
/// docs/import.md). The API key is a secret, <see cref="ApiKeySecret"/>, never stored here. The card has three blocks,
/// each with its own group: library stats, viewing stats (top and popular movies and TV) and the rest (top users and
/// platforms).
/// </summary>
public sealed class TautulliSettings
{
    public const string Section = "homepage.tautulli";

    public const string ApiKeySecret = "homepage.tautulli.apiKey";

    public const int DefaultRefreshMs = 60_000;

    /// <summary>Tautulli's address (<c>tautulliURL</c>). Organizr allows a comma separated list; HomePort uses the first.</summary>
    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = DefaultRefreshMs;

    /// <summary>Who sees the library stats (<c>homepageTautulliLibraryAuth</c>).</summary>
    public int LibraryGroupId { get; set; } = 1;

    /// <summary>Library section ids, comma separated, left out of the library stats.</summary>
    public string LibraryStatsExclude { get; set; } = string.Empty;

    /// <summary>Who sees the top and popular movies and TV (<c>homepageTautulliViewsAuth</c>).</summary>
    public int ViewsGroupId { get; set; } = 1;

    /// <summary>Library section ids, comma separated, whose items are left out of the top and popular lists.</summary>
    public string ViewingStatsExclude { get; set; } = string.Empty;

    /// <summary>Who sees the top users and platforms (<c>homepageTautulliMiscAuth</c>).</summary>
    public int MiscGroupId { get; set; } = 1;

    public bool Libraries { get; set; } = true;

    public bool TopMovies { get; set; } = true;

    public bool TopTv { get; set; } = true;

    public bool TopUsers { get; set; } = true;

    public bool TopPlatforms { get; set; } = true;

    public bool PopularMovies { get; set; } = true;

    public bool PopularTv { get; set; } = true;

    /// <summary>The card's title (<c>tautulliHeader</c>).</summary>
    public string Header { get; set; } = "Tautulli";

    public bool HeaderToggle { get; set; } = true;

    /// <summary>Top users by their Tautulli friendly name rather than their Plex user name.</summary>
    public bool FriendlyName { get; set; } = true;

    /// <summary>Organizr's API pass-through (<c>/api/v2/socks/tautulli/...</c>). Kept for later; HomePort has no pass-through yet.</summary>
    public bool SocksEnabled { get; set; }

    public int SocksGroupId { get; set; } = 999;

    /// <summary>
    /// Where Tautulli is and how to reach it: the first of the configured URLs, or null when there's none or it isn't a
    /// usable http(s) URL. A method, so it isn't written into the settings JSON.
    /// </summary>
    public IntegrationServer? Server() => IntegrationServer.Create(First(Url), DisableCertCheck, UseCustomCertificate);

    /// <summary>The first entry of a comma separated list (Organizr's URLs and keys, one key per URL).</summary>
    public static string First(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;

    /// <summary>The section ids in an exclusion list.</summary>
    public static IReadOnlySet<string> SectionIds(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
}
