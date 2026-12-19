using System.Globalization;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// The calendar card's JSON, which <c>js/widgets/calendar.js</c> lays out as a month, a week or an agenda. Days and
/// times are worked out here, in HomePort's time zone, as the *arr cards do. No addresses, keys or app ids.
/// </summary>
internal static class CalendarCard
{
    public const string Title = "Calendar";

    /// <summary>The longest stretch of days one event is drawn across.</summary>
    public const int MaxSpanDays = 62;

    /// <summary>
    /// The card. When no source could be read it says so with a <c>failure</c> (a refused key or a server without one)
    /// or throws <see cref="HttpRequestException"/> (the card's usual "couldn't be reached"); when some couldn't, a
    /// <c>problem</c> line names them.
    /// </summary>
    public static object Build(CalendarResult result)
    {
        var settings = result.Settings;
        var window = result.Window;
        var common = new
        {
            view = settings.View(),
            firstDay = settings.WeekStart(),
            today = CalendarEvent.DateText(window.Today),
            first = CalendarEvent.DateText(window.First),
            last = CalendarEvent.DateText(window.Last),
            sources = result.Sources.Select(s => new { key = s.Key, label = s.Label, color = s.Color, failed = s.Outcome != CalendarOutcome.Ok }).ToList(),
        };
        if (!result.AnyOk)
        {
            var failure = result.Failure switch
            {
                CalendarOutcome.Credentials => HomepageCardFailure.Credentials,
                CalendarOutcome.Settings => HomepageCardFailure.Settings,
                _ => throw new HttpRequestException("No calendar source could be read."),
            };
            return new { title = Title, failure, problem = Problem(result.Failed), common.view, common.firstDay, common.today, common.first, common.last, common.sources, events = Array.Empty<object>() };
        }

        var events = result.Events.Select(e => Row(e, settings, window.Zone)).ToList();
        var ahead = window.Last.DayNumber - window.Today.DayNumber;
        return new
        {
            title = Title,
            problem = Notes(result),
            common.view,
            common.firstDay,
            common.today,
            common.first,
            common.last,
            common.sources,
            events,
            empty = events.Count == 0,
            emptyText = $"Nothing on the calendar in the next {ahead} day{(ahead == 1 ? string.Empty : "s")}.",
            more = result.Total > events.Count ? $"Showing {events.Count} of {result.Total} events." : null,
        };
    }

    /// <summary>"Sonarr couldn't be read.", "Sonarr and Family couldn't be read.", "3 calendars couldn't be read."</summary>
    internal static string Problem(IReadOnlyList<CalendarSourceResult> failed) => failed.Count switch
    {
        1 => $"{failed[0].Label} couldn't be read.",
        2 => $"{failed[0].Label} and {failed[1].Label} couldn't be read.",
        _ => $"{failed.Count} calendars couldn't be read.",
    };

    /// <summary>The failed sources, then the feeds that had more than HomePort reads; null when there's nothing to say.</summary>
    internal static string? Notes(CalendarResult result)
    {
        var partial = result.Sources.Where(s => s.Partial).Select(s => s.Label).ToList();
        string?[] notes =
        [
            result.Failed.Count > 0 ? Problem(result.Failed) : null,
            partial.Count switch
            {
                0 => null,
                1 => $"{partial[0]} is too big to show in full.",
                _ => $"{partial.Count} calendars are too big to show in full.",
            },
        ];
        var text = string.Join(" ", notes.OfType<string>());
        return text.Length > 0 ? text : null;
    }

    private static object Row(CalendarEvent e, CalendarSettings settings, TimeZoneInfo zone)
    {
        var (date, lastDate, time, until) = Days(e, settings, zone);
        return new
        {
            source = CalendarSource.SourceKey(e),
            title = e.Title,
            subtitle = e.Subtitle,
            date = CalendarEvent.DateText(date),
            lastDate = CalendarEvent.DateText(lastDate),
            time,
            until,
            allDay = e.AllDay,
            downloaded = e.HasFile,
            unmonitored = !e.Monitored,
        };
    }

    /// <summary>
    /// The first and last day an event is on in <paramref name="zone"/>, and its start (and same-day end) time in the
    /// configured format. An end is exclusive: an event ending at midnight doesn't reach into the next day.
    /// </summary>
    internal static (DateOnly Date, DateOnly LastDate, string? Time, string? Until) Days(CalendarEvent e, CalendarSettings settings, TimeZoneInfo zone)
    {
        if (e.AllDay)
        {
            var day = e.Day(zone);
            var last = e.End is { } end && DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var endDay) && endDay > day ? endDay.AddDays(-1) : day;
            return (day, Clamp(day, last), null, null);
        }

        var starts = TimeZoneInfo.ConvertTime(e.StartsAt(zone), zone);
        var first = DateOnly.FromDateTime(starts.DateTime);
        var time = CalendarTimeFormat.Format(TimeOnly.FromDateTime(starts.DateTime), settings.TimeFormat);
        if (e.End is not { } endText || !DateTimeOffset.TryParse(endText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ends) || ends <= starts)
        {
            return (first, first, time, null);
        }

        var endsHere = TimeZoneInfo.ConvertTime(ends, zone);
        var lastDay = DateOnly.FromDateTime(endsHere.AddTicks(-1).DateTime);
        var until = lastDay == first ? CalendarTimeFormat.Format(TimeOnly.FromDateTime(endsHere.DateTime), settings.TimeFormat) : null;
        return (first, Clamp(first, lastDay), time, until);
    }

    private static DateOnly Clamp(DateOnly first, DateOnly last) =>
        last < first ? first : last.DayNumber - first.DayNumber > MaxSpanDays ? first.AddDays(MaxSpanDays) : last;
}
