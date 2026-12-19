using System.Globalization;
using System.Text.Json.Serialization;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// One calendar entry in HomePort's own shape, the same for every app that feeds the calendar, so a calendar can merge
/// them by sorting on <see cref="Start"/>. Documented in docs/development.md ("Calendar events").
/// </summary>
/// <param name="Source">The app: <c>sonarr</c>, <c>radarr</c>, <c>lidarr</c>, or <c>ical</c> for an iCal feed.</param>
/// <param name="Kind"><c>episode</c>, <c>movie</c>, <c>album</c> or <c>event</c>.</param>
/// <param name="Id">Unique across apps and servers: <c>&lt;source&gt;-&lt;server&gt;-&lt;app's id&gt;</c>, plus the release type for movies.</param>
/// <param name="Title">The main line: the series, the movie, the artist.</param>
/// <param name="Subtitle">The second line: <c>S01E02 · Episode title</c>, the release type, the album.</param>
/// <param name="Start">A date (<c>2026-12-18</c>) when <paramref name="AllDay"/>, else a UTC time (<c>2026-12-18T01:00:00Z</c>).</param>
/// <param name="AllDay">The app only knows the day (movie and album releases).</param>
/// <param name="HasFile">Already downloaded.</param>
/// <param name="Monitored">The app is looking out for it.</param>
/// <param name="ReleaseType">Movies: <c>cinema</c>, <c>digital</c> or <c>physical</c>; otherwise null.</param>
/// <param name="End">
/// When it ends, exclusive, in the same form as <paramref name="Start"/>; only iCal events that last have one (left out of
/// the JSON when null, so the apps' events read as before).
/// </param>
internal sealed record CalendarEvent(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string? Subtitle,
    [property: JsonPropertyName("start")] string Start,
    [property: JsonPropertyName("allDay")] bool AllDay,
    [property: JsonPropertyName("hasFile")] bool HasFile,
    [property: JsonPropertyName("monitored")] bool Monitored,
    [property: JsonPropertyName("releaseType")] string? ReleaseType,
    [property: JsonPropertyName("end"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? End = null)
{
    private const string DateFormat = "yyyy-MM-dd";
    private const string InstantFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public static string DateText(DateOnly date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static string InstantText(DateTimeOffset instant) => instant.UtcDateTime.ToString(InstantFormat, CultureInfo.InvariantCulture);

    /// <summary>When it starts: a timed event's moment, an all-day event's midnight in <paramref name="zone"/>.</summary>
    public DateTimeOffset StartsAt(TimeZoneInfo zone) =>
        AllDay
            ? CalendarWindow.Midnight(DateOnly.ParseExact(Start, DateFormat, CultureInfo.InvariantCulture), zone)
            : DateTimeOffset.ParseExact(Start, InstantFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    /// <summary>The day it's on in <paramref name="zone"/>.</summary>
    public DateOnly Day(TimeZoneInfo zone) =>
        AllDay
            ? DateOnly.ParseExact(Start, DateFormat, CultureInfo.InvariantCulture)
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(StartsAt(zone), zone).DateTime);
}

/// <summary>
/// The days the calendar covers: <see cref="Integrations.Arr.CalendarWindowSettings.PastDays"/> before today to
/// <see cref="Integrations.Arr.CalendarWindowSettings.FutureDays"/> after it, whole days in HomePort's time zone.
/// </summary>
internal sealed record CalendarWindow(DateOnly Today, DateOnly First, DateOnly Last, TimeZoneInfo Zone)
{
    public static CalendarWindow For(DateTimeOffset now, TimeZoneInfo zone, int pastDays, int futureDays)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var max = Integrations.Arr.CalendarWindowSettings.MaxDays;
        return new CalendarWindow(today, today.AddDays(-Math.Clamp(pastDays, 0, max)), today.AddDays(Math.Clamp(futureDays, 0, max)), zone);
    }

    /// <summary>
    /// What to ask the apps for: a day more on each side, since apps keep release days at midnight UTC, which can be the
    /// day before or after here. <see cref="Contains"/> trims it to the window.
    /// </summary>
    public (DateTimeOffset Start, DateTimeOffset End) Query => (Midnight(First.AddDays(-1), Zone), Midnight(Last.AddDays(2), Zone));

    public bool Contains(CalendarEvent calendarEvent)
    {
        var day = calendarEvent.Day(Zone);
        return day >= First && day <= Last;
    }

    /// <summary>The start of <paramref name="date"/> in <paramref name="zone"/> (an hour later if a clock change skips midnight).</summary>
    public static DateTimeOffset Midnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
