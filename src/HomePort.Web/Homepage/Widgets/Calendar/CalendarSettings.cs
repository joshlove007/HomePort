using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// The calendar card's settings, section <c>homepage.calendar</c> (Organizr's <c>calendar*</c> keys, docs/spec/settings.md).
/// The section is shared: <see cref="PastDays"/> and <see cref="FutureDays"/> are also the window of the Sonarr, Radarr
/// and Lidarr cards (<c>CalendarWindowSettings</c>), so pages that save it merge their properties into the section
/// instead of replacing it. The iCal addresses can carry a private token, so they're a secret
/// (<see cref="IcalSecret"/>, comma separated like Organizr's <c>calendariCal</c>); <see cref="IcalFeeds"/> holds each
/// feed's name, colour and group by the same position.
/// </summary>
public sealed class CalendarSettings
{
    public const string Section = "homepage.calendar";

    public const string IcalSecret = "homepage.calendar.ical";

    /// <summary>The most iCal feeds one calendar reads; more are ignored.</summary>
    public const int MaxFeeds = 20;

    /// <summary>The most events the card and the routes return, whatever <see cref="Limit"/> says.</summary>
    public const int MaxLimit = 5000;

    /// <summary>Days back from today (<c>calendarStart</c>).</summary>
    public int PastDays { get; set; } = 14;

    /// <summary>Days ahead of today (<c>calendarEnd</c>).</summary>
    public int FutureDays { get; set; } = 14;

    /// <summary><c>calendarDefault</c>: <c>month</c>, <c>week</c> or <c>agenda</c> (Organizr's own view names are understood too, see <see cref="View"/>).</summary>
    public string DefaultView { get; set; } = "month";

    /// <summary><c>calendarFirstDay</c>: 0 Sunday to 6 Saturday.</summary>
    public int FirstDay { get; set; } = 1;

    /// <summary><c>calendarTimeFormat</c>, see <see cref="CalendarTimeFormat"/>.</summary>
    public string TimeFormat { get; set; } = CalendarTimeFormat.Default;

    /// <summary><c>calendarLimit</c>: the most events shown.</summary>
    public int Limit { get; set; } = 1000;

    /// <summary><c>calendarRefresh</c>.</summary>
    public int RefreshMs { get; set; } = 60_000;

    public string SonarrColor { get; set; } = CalendarColors.Blue;

    public string RadarrColor { get; set; } = CalendarColors.Orange;

    public string LidarrColor { get; set; } = CalendarColors.Green;

    public string CouchpotatoColor { get; set; } = CalendarColors.Teal;

    public string SickrageColor { get; set; } = CalendarColors.Indigo;

    public string TraktColor { get; set; } = CalendarColors.Red;

    /// <summary>Each iCal feed's name, colour and group, by its position in the address list.</summary>
    public List<IcalFeedSettings> IcalFeeds { get; set; } = [];

    /// <summary>Skip TLS verification for the iCal feeds.</summary>
    public bool IcalDisableCertCheck { get; set; }

    /// <summary>Check the iCal feeds' TLS certificates against the uploaded CA.</summary>
    public bool IcalUseCustomCertificate { get; set; }

    /// <summary>
    /// The view the card opens in: <c>month</c>, <c>week</c> or <c>agenda</c>. Organizr's calendar names its views after
    /// FullCalendar's (<c>basicWeek</c>, <c>listWeek</c>...): anything with "list", "agenda" or "day" in it becomes the
    /// agenda (HomePort has no single-day grid), anything else with "week" the week.
    /// </summary>
    public string View()
    {
        var view = (DefaultView ?? string.Empty).Trim().ToLowerInvariant();
        return view.Length == 0 || view.Contains("month", StringComparison.Ordinal) ? "month"
            : view.Contains("list", StringComparison.Ordinal) || view.Contains("agenda", StringComparison.Ordinal) || view.Contains("day", StringComparison.Ordinal) ? "agenda"
            : view.Contains("week", StringComparison.Ordinal) ? "week"
            : "month";
    }

    public int WeekStart() => FirstDay is >= 0 and <= 6 ? FirstDay : 1;

    public int EffectiveLimit() => Limit <= 0 ? 1000 : Math.Min(Limit, MaxLimit);

    /// <summary>The colour chosen for an app source (<see cref="CalendarColors.Apps"/>), or its default.</summary>
    public string ColorOf(string app)
    {
        var chosen = app switch
        {
            "sonarr" => SonarrColor,
            "radarr" => RadarrColor,
            "lidarr" => LidarrColor,
            "couchpotato" => CouchpotatoColor,
            "sickrage" => SickrageColor,
            "trakt" => TraktColor,
            _ => null,
        };
        return CalendarColors.IsValid(chosen) ? chosen! : CalendarColors.DefaultFor(app);
    }

    /// <summary>
    /// The configured feeds: each non-empty address in the first <see cref="MaxFeeds"/> places of <paramref name="urls"/>
    /// (the secret, by position) with its settings, or defaults for a place that has none (an import brings addresses only).
    /// </summary>
    public IReadOnlyList<IcalFeed> Feeds(IReadOnlyList<string> urls) =>
        [.. urls.Take(MaxFeeds)
            .Select((url, index) => (Url: url.Trim(), Index: index))
            .Where(place => place.Url.Length > 0)
            .Select(place => new IcalFeed(place.Index, place.Url, FeedAt(place.Index)))];

    /// <summary>The settings of the feed in place <paramref name="index"/>, with defaults for anything missing or invalid.</summary>
    public IcalFeedSettings FeedAt(int index)
    {
        var saved = index < IcalFeeds.Count ? IcalFeeds[index] : null;
        var name = saved?.Name?.Trim();
        return new IcalFeedSettings
        {
            Name = string.IsNullOrEmpty(name) ? $"Calendar {index + 1}" : name,
            Color = CalendarColors.IsValid(saved?.Color) ? saved!.Color : CalendarColors.ForFeed(index),
            GroupId = saved?.GroupId ?? GroupLevels.Guest,
        };
    }

    /// <summary>Organizr's comma-separated address list, entry by entry, empty places kept.</summary>
    public static IReadOnlyList<string> Addresses(string? secret) =>
        string.IsNullOrWhiteSpace(secret) ? [] : secret.Split(',', StringSplitOptions.TrimEntries);
}

/// <summary>One iCal feed's display settings. <see cref="GroupId"/> is who may see its events (999: whoever sees the card).</summary>
public sealed class IcalFeedSettings
{
    public string Name { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;

    public int GroupId { get; set; } = GroupLevels.Guest;
}

/// <summary>A configured feed: its place in the address list, its address (a secret: never logged or shown) and settings.</summary>
public sealed record IcalFeed(int Index, string Url, IcalFeedSettings Settings)
{
    public string Key => $"ical-{Index}";
}

/// <summary>
/// The colours a calendar source can have. Each is at least 3:1 against the card's surface and the page background in
/// both themes (WCAG's non-text contrast), and every event also names its source in text, so colour is never the only cue.
/// </summary>
public static partial class CalendarColors
{
    public const string Blue = "#3b82f6";
    public const string Orange = "#ea580c";
    public const string Green = "#16a34a";
    public const string Purple = "#9333ea";
    public const string Pink = "#db2777";
    public const string Teal = "#0d9488";
    public const string Red = "#dc2626";
    public const string Amber = "#b45309";
    public const string Slate = "#64748b";
    public const string Indigo = "#6366f1";

    public static IReadOnlyList<(string Value, string Name)> Palette { get; } =
    [
        (Blue, "Blue"), (Orange, "Orange"), (Green, "Green"), (Purple, "Purple"), (Pink, "Pink"),
        (Teal, "Teal"), (Red, "Red"), (Amber, "Amber"), (Slate, "Slate"), (Indigo, "Indigo"),
    ];

    /// <summary>The apps that feed the calendar, their names and default colours.</summary>
    public static IReadOnlyList<(string Source, string Label, string Default)> Apps { get; } =
    [
        ("sonarr", "Sonarr", Blue), ("radarr", "Radarr", Orange), ("lidarr", "Lidarr", Green),
        ("couchpotato", "CouchPotato", Teal), ("sickrage", "SickRage", Indigo), ("trakt", "Trakt", Red),
    ];

    public static string DefaultFor(string app) => Apps.FirstOrDefault(a => a.Source == app).Default ?? Slate;

    /// <summary>A default for feed number <paramref name="index"/>, after the three the *arr apps start with.</summary>
    public static string ForFeed(int index) => Palette[(3 + index) % Palette.Count].Value;

    /// <summary>A <c>#rrggbb</c> colour; nothing else is ever put in a style.</summary>
    public static bool IsValid(string? color) => color is not null && HexColor().IsMatch(color);

    public static string NameOf(string color) =>
        Palette.FirstOrDefault(entry => string.Equals(entry.Value, color, StringComparison.OrdinalIgnoreCase)).Name ?? color;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();
}
