using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>A feed's events for a window, and whether its work budget or event limit cut them short.</summary>
internal sealed record IcalExpansion(IReadOnlyList<CalendarEvent> Events, bool Partial);

/// <summary>
/// How much work one feed's expansion may do: one unit per rule period, candidate day, event and exception date, so a
/// hostile feed (ancient starts, huge COUNTs, long BY lists, thousands of EXDATEs) stops after a bounded amount of CPU.
/// Also where the expansion notices cancellation.
/// </summary>
internal sealed class IcalBudget(int units, CancellationToken cancellationToken)
{
    public const int PerFeed = 500_000;

    private const int CheckEvery = 4096;

    private long _left = units;
    private int _sinceCheck;

    /// <summary>The budget ran out: whatever was being expanded was cut short.</summary>
    public bool Spent { get; private set; }

    /// <summary>Spends <paramref name="units"/>; false (from then on) once the budget is gone. Throws when cancelled.</summary>
    public bool Take(int units = 1)
    {
        if (Spent)
        {
            return false;
        }

        _sinceCheck += units;
        if (_sinceCheck >= CheckEvery)
        {
            _sinceCheck = 0;
            cancellationToken.ThrowIfCancellationRequested();
        }

        _left -= units;
        Spent = _left < 0;
        return !Spent;
    }
}

/// <summary>One VEVENT as written: its first start, how long it lasts and how it repeats.</summary>
internal sealed record IcalEvent(
    string Uid, string Title, string? Location, IcalTime Start, IcalTime? End, TimeSpan? Duration, IcalRule? Rule,
    IReadOnlyList<IcalTime> ExDates, IReadOnlyList<IcalTime> RDates, IcalTime? RecurrenceId, bool Cancelled);

/// <summary>
/// A feed's events, read once per download and expanded for a window on request (docs/development.md, "Calendar").
/// What's understood: VEVENT's DTSTART, DTEND or DURATION, SUMMARY, LOCATION, UID, STATUS (cancelled events are left
/// out), CLASS (private and confidential events show as "Busy" without a location), RRULE (see <see cref="IcalRule"/>),
/// RDATE, EXDATE and RECURRENCE-ID (a changed or cancelled instance of a repeating event); all-day dates, UTC times,
/// TZID times (<see cref="IcalZones"/>) and floating times. Everything else (VTODO, VALARM, attendees...) is ignored.
/// </summary>
internal sealed class IcalCalendar
{
    /// <summary>The most VEVENTs read from one feed.</summary>
    public const int MaxEvents = 10_000;

    /// <summary>The most events one feed gives for a window.</summary>
    public const int MaxOccurrences = 5_000;

    public const int MaxTextLength = 200;

    private readonly IcalComponent _root;

    private IcalCalendar(IcalComponent root, IReadOnlyList<IcalEvent> events)
    {
        _root = root;
        Events = events;
    }

    public IReadOnlyList<IcalEvent> Events { get; }

    /// <summary>The calendar in <paramref name="text"/>, or null when it isn't one (no <c>BEGIN:VCALENDAR</c>).</summary>
    public static IcalCalendar? Read(string text)
    {
        if (IcalReader.Parse(text) is not { } root)
        {
            return null;
        }

        var events = root.Children.Where(c => c.Name == "VEVENT").Take(MaxEvents).Select(Event).OfType<IcalEvent>().ToList();
        return new IcalCalendar(root, events);
    }

    /// <summary>
    /// The events of the feed in place <paramref name="feed"/> that overlap <paramref name="window"/>'s days (in its time
    /// zone), every repeat expanded, unsorted. The work is bounded: at most <see cref="MaxOccurrences"/> events and
    /// <see cref="IcalBudget.PerFeed"/> steps (rule periods, candidate days, exception dates) for the whole feed; when
    /// either runs out it stops and says the result is <see cref="IcalExpansion.Partial"/>. Throws
    /// <see cref="OperationCanceledException"/> soon after <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public IcalExpansion Expand(int feed, CalendarWindow window, CancellationToken cancellationToken)
    {
        var budget = new IcalBudget(IcalBudget.PerFeed, cancellationToken);
        var zones = new IcalZones(_root, window.Zone, window.First.Year - 1, window.Last.Year + 1);
        var range = new Range(window, CalendarWindow.Midnight(window.First, window.Zone), CalendarWindow.Midnight(window.Last.AddDays(1), window.Zone));
        var overrides = Events.Where(e => e.RecurrenceId is not null)
            .GroupBy(e => e.Uid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var results = new List<CalendarEvent>();
        foreach (var calendarEvent in Events)
        {
            if (results.Count >= MaxOccurrences || !budget.Take())
            {
                return new IcalExpansion(results, Partial: true);
            }

            try
            {
                if (calendarEvent.RecurrenceId is not null)
                {
                    // A changed instance stands on its own; a cancelled one only hides the instance it replaces.
                    if (!calendarEvent.Cancelled)
                    {
                        Add(results, feed, calendarEvent, zones, range, [], single: true, budget);
                    }

                    continue;
                }

                if (!calendarEvent.Cancelled)
                {
                    Add(results, feed, calendarEvent, zones, range, overrides.GetValueOrDefault(calendarEvent.Uid) ?? [], single: false, budget);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // A date at the very edge of the calendar (year 1 or 9999): that event is left out.
            }
        }

        return new IcalExpansion(results, budget.Spent || results.Count >= MaxOccurrences);
    }

    private sealed record Range(CalendarWindow Window, DateTimeOffset From, DateTimeOffset To);

    private static void Add(List<CalendarEvent> results, int feed, IcalEvent e, IcalZones zones, Range range, List<IcalEvent> overrides, bool single, IcalBudget budget)
    {
        // Every exception date and replaced instance is converted once for this event: that's work too.
        if (!budget.Take(e.ExDates.Count + overrides.Count + (single ? 0 : e.RDates.Count)))
        {
            return;
        }

        if (e.Start.IsDate)
        {
            AddDates(results, feed, e, range, overrides, single, budget);
        }
        else
        {
            AddTimes(results, feed, e, zones, range, overrides, single, budget);
        }
    }

    private static void AddDates(List<CalendarEvent> results, int feed, IcalEvent e, Range range, List<IcalEvent> overrides, bool single, IcalBudget budget)
    {
        var start = DateOnly.FromDateTime(e.Start.Value);
        var days = e.End is { } end ? DateOnly.FromDateTime(end.Value).DayNumber - start.DayNumber
            : e.Duration is { } duration ? (int)duration.TotalDays
            : 1;
        days = Math.Clamp(days, 1, 366);
        var (first, last) = (range.Window.First, range.Window.Last);
        var skip = e.ExDates.Concat(overrides.Select(o => o.RecurrenceId!)).Select(t => DateOnly.FromDateTime(t.Value)).ToHashSet();

        void Emit(DateOnly day)
        {
            if (day <= last && day.AddDays(days - 1) >= first && !skip.Contains(day) && results.Count < MaxOccurrences)
            {
                results.Add(Build(feed, e, CalendarEvent.DateText(day), days > 1 ? CalendarEvent.DateText(day.AddDays(days)) : null, allDay: true));
            }
        }

        var rule = single ? null : e.Rule;
        var from = first.AddDays(-days - 1).ToDateTime(TimeOnly.MinValue);
        var occurrences = rule?.Occurrences(e.Start.Value, from, at => PastUntil(rule.Until, at, null), budget) ?? [e.Start.Value];
        foreach (var at in occurrences)
        {
            var day = DateOnly.FromDateTime(at);
            if (day > last || results.Count >= MaxOccurrences)
            {
                break;
            }

            Emit(day);
        }

        if (!single)
        {
            foreach (var extra in e.RDates.Select(r => DateOnly.FromDateTime(r.Value)).Distinct())
            {
                Emit(extra);
            }
        }
    }

    private static void AddTimes(List<CalendarEvent> results, int feed, IcalEvent e, IcalZones zones, Range range, List<IcalEvent> overrides, bool single, IcalBudget budget)
    {
        DateTimeOffset Instant(DateTime local) => e.Start.Kind == IcalTimeKind.Utc
            ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero)
            : zones.ToInstant(local, e.Start.TzId);

        var begins = zones.ToInstant(e.Start);
        var length = e.End is { } end ? zones.ToInstant(end) - begins : e.Duration ?? TimeSpan.Zero;
        length = length < TimeSpan.Zero ? TimeSpan.Zero : length > TimeSpan.FromDays(366) ? TimeSpan.FromDays(366) : length;

        // EXDATEs and replaced instances by moment; a date-only EXDATE removes that day's instance.
        var skipMoments = e.ExDates.Where(t => !t.IsDate).Concat(overrides.Select(o => o.RecurrenceId!).Where(t => !t.IsDate))
            .Select(t => zones.ToInstant(t)).ToHashSet();
        var skipDays = e.ExDates.Where(t => t.IsDate).Select(t => DateOnly.FromDateTime(t.Value)).ToHashSet();

        void Emit(DateTimeOffset at, DateTime local)
        {
            var ends = at + length;
            var inside = at < range.To && (length > TimeSpan.Zero ? ends > range.From : at >= range.From);
            if (inside && !skipMoments.Contains(at) && !skipDays.Contains(DateOnly.FromDateTime(local)) && results.Count < MaxOccurrences)
            {
                results.Add(Build(feed, e, CalendarEvent.InstantText(at), length > TimeSpan.Zero ? CalendarEvent.InstantText(ends) : null, allDay: false));
            }
        }

        var rule = single ? null : e.Rule;
        // Wall-clock bounds with two days to spare either way: no zone is more than 14 hours from UTC.
        var from = range.From.UtcDateTime.AddDays(-2) - length;
        var to = range.To.UtcDateTime.AddDays(2);
        var occurrences = rule?.Occurrences(e.Start.Value, from, local => PastUntil(rule.Until, local, Instant), budget) ?? [e.Start.Value];
        foreach (var local in occurrences)
        {
            if (local > to || results.Count >= MaxOccurrences)
            {
                break;
            }

            Emit(Instant(local), local);
        }

        if (!single)
        {
            foreach (var extra in e.RDates.Where(r => !r.IsDate).Select(r => (At: zones.ToInstant(r), Local: r.Value)).DistinctBy(r => r.At))
            {
                Emit(extra.At, extra.Local);
            }
        }
    }
    /// <summary>Whether a wall-clock start is after UNTIL: a UTC UNTIL is compared as a moment, a date by day, else as written.</summary>
    private static bool PastUntil(IcalTime? until, DateTime local, Func<DateTime, DateTimeOffset>? instant) => until switch
    {
        null => false,
        { Kind: IcalTimeKind.Date } => local.Date > until.Value.Date,
        { Kind: IcalTimeKind.Utc } when instant is not null => instant(local).UtcDateTime > until.Value,
        _ => local > until.Value,
    };

    private static CalendarEvent Build(int feed, IcalEvent e, string start, string? end, bool allDay)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{e.Uid}|{start}")))[..16];
        return new CalendarEvent("ical", "event", $"ical-{feed}-{hash}", e.Title, e.Location, start, allDay, false, true, null, end);
    }

    private static IcalEvent? Event(IcalComponent component)
    {
        if (IcalReader.Time(component.First("DTSTART")) is not { } start)
        {
            return null;
        }

        var end = IcalReader.Time(component.First("DTEND"));
        if (end is not null && end.IsDate != start.IsDate)
        {
            end = null;
        }

        var hidden = component.First("CLASS")?.Value.Trim().ToUpperInvariant() is "PRIVATE" or "CONFIDENTIAL";
        var title = hidden ? "Busy" : Clean(component.First("SUMMARY")?.Value) ?? "Untitled event";
        var location = hidden ? null : Clean(component.First("LOCATION")?.Value);
        var uid = Clean(component.First("UID")?.Value) ?? $"{title}|{component.First("DTSTART")!.Value}";
        return new IcalEvent(
            uid, title, location, start, end,
            IcalReader.Duration(component.First("DURATION")?.Value),
            component.First("RRULE") is { } rule ? IcalRule.Parse(rule.Value) : null,
            [.. IcalReader.Times(component.All("EXDATE")).Take(1000)],
            [.. IcalReader.Times(component.All("RDATE")).Take(1000)],
            IcalReader.Time(component.First("RECURRENCE-ID")),
            string.Equals(component.First("STATUS")?.Value.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase));
    }

    private static string? Clean(string? value)
    {
        var text = value is null ? string.Empty : IcalReader.Text(value);
        return text.Length == 0 ? null : text.Length > MaxTextLength ? text[..MaxTextLength].TrimEnd() + "…" : text;
    }
}
