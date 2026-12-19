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
    /// The card. When no source could be read it says so with a <c>failure</c> (a refused key, a server without one, or
    /// <c>unavailable</c> when none answered) and <c>failureNames</c>, the sources' labels, so the panel can say "Sonarr
    /// and Holidays didn't answer"; when only some couldn't, the grid is drawn and each source says whether it failed
    /// (<c>failed</c>, and <c>fix</c> when its settings need a look), for the line under it. <c>problem</c> sums it all up
    /// in a sentence and <c>tooBig</c> names the feeds that are only partly shown. Labels are app names and the admin's
    /// feed names, never an address.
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
            sources = result.Sources.Select(s => new
            {
                key = s.Key,
                label = s.Label,
                color = s.Color,
                failed = s.Outcome != CalendarOutcome.Ok,
                fix = s.Outcome is CalendarOutcome.Credentials or CalendarOutcome.Settings,
            }).ToList(),
        };
        if (!result.AnyOk)
        {
            var failure = result.Failure switch
            {
                CalendarOutcome.Credentials => HomepageCardFailure.Credentials,
                CalendarOutcome.Settings => HomepageCardFailure.Settings,
                _ => HomepageCardFailure.Unavailable,
            };
            // A refused key or missing setting names the sources that need it; otherwise every source that didn't answer.
            var failureNames = result.Failed
                .Where(s => result.Failure is not (CalendarOutcome.Credentials or CalendarOutcome.Settings) || s.Outcome == result.Failure)
                .Select(s => s.Label)
                .ToList();
            return new { title = Title, failure, failureNames, problem = Problem(result.Failed), common.view, common.firstDay, common.today, common.first, common.last, common.sources, events = Array.Empty<object>() };
        }

        var events = result.Events.Select(e => Row(e, settings, window)).ToList();
        var ahead = window.Last.DayNumber - window.Today.DayNumber;
        return new
        {
            title = Title,
            problem = Notes(result),
            tooBig = TooBig(result),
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
        string?[] notes = [result.Failed.Count > 0 ? Problem(result.Failed) : null, TooBig(result)];
        var text = string.Join(" ", notes.OfType<string>());
        return text.Length > 0 ? text : null;
    }

    /// <summary>"Family is too big to show in full.", "2 calendars are too big to show in full."; null when none is.</summary>
    internal static string? TooBig(CalendarResult result)
    {
        var partial = result.Sources.Where(s => s.Partial).Select(s => s.Label).ToList();
        return partial.Count switch
        {
            0 => null,
            1 => $"{partial[0]} is too big to show in full.",
            _ => $"{partial.Count} calendars are too big to show in full.",
        };
    }

    private static object Row(CalendarEvent e, CalendarSettings settings, CalendarWindow window)
    {
        var days = Days(e, settings, window);
        return new
        {
            source = CalendarSource.SourceKey(e),
            title = e.Title,
            subtitle = e.Subtitle,
            date = CalendarEvent.DateText(days.Date),
            lastDate = CalendarEvent.DateText(days.LastDate),
            endDate = CalendarEvent.DateText(days.EndDate),
            time = days.Time,
            endTime = days.EndTime,
            allDay = e.AllDay,
            downloaded = e.HasFile,
            unmonitored = !e.Monitored,
        };
    }

    /// <summary>
    /// When an event is, in <paramref name="window"/>'s time zone: <c>Date</c> and <c>EndDate</c> are its real first and
    /// last day (an end is exclusive: ending at midnight doesn't reach into the next day); <c>LastDate</c> is the last
    /// day to draw it on, at most <see cref="MaxSpanDays"/> after the first day it's visible in the window; <c>Time</c>
    /// and <c>EndTime</c> are its start and end in the configured format (timed events only).
    /// </summary>
    internal static (DateOnly Date, DateOnly LastDate, DateOnly EndDate, string? Time, string? EndTime) Days(CalendarEvent e, CalendarSettings settings, CalendarWindow window)
    {
        var zone = window.Zone;
        if (e.AllDay)
        {
            var day = e.Day(zone);
            var last = e.End is { } end && DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var endDay) && endDay > day ? endDay.AddDays(-1) : day;
            return (day, Drawn(day, last, window), last, null, null);
        }

        var starts = TimeZoneInfo.ConvertTime(e.StartsAt(zone), zone);
        var first = DateOnly.FromDateTime(starts.DateTime);
        var time = CalendarTimeFormat.Format(TimeOnly.FromDateTime(starts.DateTime), settings.TimeFormat);
        if (e.End is not { } endText || !DateTimeOffset.TryParse(endText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ends) || ends <= starts)
        {
            return (first, first, first, time, null);
        }

        var endsHere = TimeZoneInfo.ConvertTime(ends, zone);
        var lastDay = DateOnly.FromDateTime(endsHere.AddTicks(-1).DateTime);
        // An end at midnight closes the day before; a stretch of days ending then has no "until" time on its last day.
        var endTime = lastDay > first && endsHere.TimeOfDay == TimeSpan.Zero ? null : CalendarTimeFormat.Format(TimeOnly.FromDateTime(endsHere.DateTime), settings.TimeFormat);
        return (first, Drawn(first, lastDay, window), lastDay, time, endTime);
    }

    /// <summary>The last day to draw an event from <paramref name="first"/> to <paramref name="last"/> on: in the window, and capped from where it becomes visible.</summary>
    private static DateOnly Drawn(DateOnly first, DateOnly last, CalendarWindow window)
    {
        var visible = first < window.First ? window.First : first;
        var cap = visible.AddDays(MaxSpanDays);
        var drawn = last > cap ? cap : last;
        return drawn < first ? first : drawn;
    }
}