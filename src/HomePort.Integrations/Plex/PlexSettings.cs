namespace HomePort.Integrations.Plex;

/// <summary>
/// The Plex homepage widget's settings, section <c>homepage.plex</c>. Property names are the contract the importer
/// writes (docs/import.md); the token and the server's machine id are secrets (<see cref="TokenSecret"/>,
/// <see cref="MachineIdSecret"/>), never properties here.
/// </summary>
public sealed class PlexSettings
{
    public const string Section = "homepage.plex";

    public const string TokenSecret = "homepage.plex.token";

    public const string MachineIdSecret = "homepage.plex.machineId";

    public string Url { get; set; } = string.Empty;

    /// <summary>The portal tab Plex is opened in; links then go to <c>&lt;tabUrl&gt;/web/index.html</c>.</summary>
    public string TabUrl { get; set; } = string.Empty;

    public string TabName { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public bool Streams { get; set; }

    public int StreamsGroupId { get; set; } = 1;

    /// <summary>Library section ids, comma separated, whose sessions aren't shown.</summary>
    public string StreamsExclude { get; set; } = string.Empty;

    public bool Recent { get; set; }

    public int RecentGroupId { get; set; } = 1;

    public string RecentExclude { get; set; } = string.Empty;

    public bool Playlist { get; set; }

    public int PlaylistGroupId { get; set; } = 1;

    /// <summary>Library section ids, comma separated, whose items the search route (<c>/api/v2/homepage/plex/search/{query}</c>) leaves out.</summary>
    public string SearchExclude { get; set; } = string.Empty;

    /// <summary>Kept as imported; HomePort always uses the recently added hub.</summary>
    public string RecentlyAddedMethod { get; set; } = "legacy";

    public int StreamRefreshMs { get; set; } = 60_000;

    public int RecentRefreshMs { get; set; } = 60_000;

    /// <summary>Recently added items per type (movies, TV, music).</summary>
    public int RecentLimit { get; set; } = 50;

    public bool ShowStreamNames { get; set; }

    public int ShowStreamNamesGroupId { get; set; } = 1;

    public bool ShowStreamNamesWithoutIp { get; set; }

    public int ShowStreamNamesWithoutIpGroupId { get; set; } = 1;

    /// <summary>Now playing shows Tautulli's friendly names (from the Tautulli widget's connection) instead of Plex user names.</summary>
    public bool UseCustomStreamNames { get; set; }

    /// <summary>Artwork is fetched at this multiple of the display size (1 to 3).</summary>
    public int CacheImageSize { get; set; } = 2;

    /// <summary>The section ids in an exclusion list (<see cref="StreamsExclude"/>, <see cref="RecentExclude"/>).</summary>
    public static IReadOnlySet<string> SectionIds(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
}
