namespace HomePort.Integrations.Arr;

/// <summary>
/// The settings of one *arr app, sections <c>homepage.sonarr</c>, <c>homepage.radarr</c> and <c>homepage.lidarr</c>
/// (names and defaults are the importer's contract in docs/import.md). The API key is a secret,
/// <c>homepage.&lt;app&gt;.token</c>, never stored here. Like Organizr, <see cref="Url"/> may list several servers,
/// comma separated, each with the API key in the same position of the stored key list.
/// </summary>
public sealed class ArrSettings
{
    public string Url { get; set; } = string.Empty;

    /// <summary>Include unmonitored episodes and movies in the calendar (Sonarr and Radarr).</summary>
    public bool Unmonitored { get; set; }

    /// <summary>Radarr: which release dates become calendar events.</summary>
    public bool CinemaRelease { get; set; }

    public bool DigitalRelease { get; set; }

    public bool PhysicalRelease { get; set; } = true;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary>The upcoming card's refresh interval (HomePort's own; Organizr's calendar used <c>calendarRefresh</c>).</summary>
    public int CalendarRefreshMs { get; set; } = 60_000;

    /// <summary>The queue card's refresh interval (<c>homepageSonarrQueueRefresh</c>, <c>homepageRadarrQueueRefresh</c>).</summary>
    public int QueueRefreshMs { get; set; } = 60_000;

    /// <summary>The configured URLs, in order. A method, not a property, so it isn't written into the settings JSON.</summary>
    public IReadOnlyList<string> Urls() => SplitList(Url);

    /// <summary>Organizr's comma-separated lists (URLs, API keys): trimmed, empty entries dropped.</summary>
    public static IReadOnlyList<string> SplitList(string? text) =>
        (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// The calendar's date window, section <c>homepage.calendar</c>: Organizr's <c>calendarStart</c> and <c>calendarEnd</c>,
/// shared by every app that feeds the calendar.
/// </summary>
public sealed class CalendarWindowSettings
{
    public const string Section = "homepage.calendar";

    /// <summary>The longest window either way, so a typo can't ask an app for years of events.</summary>
    public const int MaxDays = 365;

    /// <summary>Days back from today (<c>calendarStart</c>).</summary>
    public int PastDays { get; set; } = 14;

    /// <summary>Days ahead of today (<c>calendarEnd</c>).</summary>
    public int FutureDays { get; set; } = 14;
}
