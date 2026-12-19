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

    /// <summary>Units spent between looks at the cancellation token.</summary>
    internal const int CheckEvery = 4096;

    private readonly long _total = units;
    private long _left = units;
    private int _sinceCheck;

    /// <summary>Units spent so far, including the take that ran out (so tests can measure work instead of time).</summary>
    public long Used => _total - _left;

    /// <summary>The budget ran out: whatever was being expanded was cut short.</summary>
    public bool Spent { get; private set; }

    /// <summary>A rule was cut short for another reason (its COUNT out of reach, its period limit): the result is partial.</summary>
    public bool Cut { get; private set; }

    public void MarkCut() => Cut = true;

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
    string Uid, string Title, string? Location, IcalTime Start, IcalTime? End, IcalDuration? Duration, IcalRule? Rule,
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

    public const int MaxUidLength = 1_000;

    private readonly IcalComponent _root;

    private IcalCalendar(IcalComponent root, IReadOnlyList<IcalEvent> events, bool truncated)
    {
        _root = root;
        Events = events;
        Truncated = truncated;
    }

    public IReadOnlyList<IcalEvent> Events { get; }

    /// <summary>The feed has more than <see cref="MaxEvents"/> VEVENTs; the rest weren't read.</summary>
    public bool Truncated { get; }

    /// <summary>The calendar in <paramref name="text"/>, or null when it isn't one (no <c>BEGIN:VCALENDAR</c>).</summary>
    public static IcalCalendar? Read(string text)
    {
        if (IcalReader.Parse(text) is not { } root)
        {
            return null;
        }

        var vevents = root.Children.Where(c => c.Name == "VEVENT").Take(MaxEvents + 1).ToList();
        var events = vevents.Take(MaxEvents).Select(Event).OfType<IcalEvent>().ToList();
        return new IcalCalendar(root, events, vevents.Count > MaxEvents);
    }

    /// <summary>
    /// The events of the feed in place <paramref name="feed"/> that overlap <paramref name="window"/>'s days (in its time
    /// zone), every repeat expanded, unsorted. The work is bounded: at most <see cref="MaxOccurrences"/> events and
    /// <see cref="IcalBudget.PerFeed"/> steps (rule periods, candidate days, exception dates) for the whole feed; when
    /// either runs out it stops and says the result is <see cref="IcalExpansion.Partial"/>. Throws
    /// <see cref="OperationCanceledException"/> soon after <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public IcalExpansion Expand(int feed, CalendarWindow window, CancellationToken cancellationToken) =>
        Expand(feed, window, new IcalBudget(IcalBudget.PerFeed, cancellationToken));

    /// <summary><see cref="Expand(int, CalendarWindow, CancellationToken)"/> with the caller's budget (tests count its work).</summary>
    internal IcalExpansion Expand(int feed, CalendarWindow window, IcalBudget budget)
    {
        var zones = new IcalZones(_root, window.Zone, window.First.Year - 1, window.Last.Year + 1, budget);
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

        return new IcalExpansion(results, Truncated || budget.Spent || budget.Cut || results.Count >= MaxOccurrences);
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
            : e.Duration is { } duration ? duration.Days
            : 1;
        // Not capped: a long event's real end is what the API reports and what decides whether it overlaps the window
        // (the card caps what it draws). Only kept within the calendar's range.
        days = Math.Max(days, 1);
        var (first, last) = (range.Window.First, range.Window.Last);
        int Span(DateOnly day) => (int)Math.Min(days, DateOnly.MaxValue.DayNumber - day.DayNumber);
        // An exception keeps the id of the instance it replaces: its RECURRENCE-ID, not where it moved.
        var identity = single && e.RecurrenceId is { } replaced ? CalendarEvent.DateText(DateOnly.FromDateTime(replaced.Value)) : null;
        var skip = e.ExDates.Concat(overrides.Select(o => o.RecurrenceId!)).Select(t => DateOnly.FromDateTime(t.Value)).ToHashSet();
        // An RDATE that repeats DTSTART or a rule's day is the same instance, shown once.
        var emitted = new HashSet<DateOnly>();

        void Emit(DateOnly day)
        {
            if (day <= last && day.AddDays(Span(day) - 1) >= first && !skip.Contains(day) && results.Count < MaxOccurrences && emitted.Add(day))
            {
                results.Add(Build(feed, e, CalendarEvent.DateText(day), days > 1 ? CalendarEvent.DateText(day.AddDays(Span(day))) : null, allDay: true, identity));
            }
        }

        var rule = single ? null : e.Rule;
        var from = DateOnly.FromDayNumber((int)Math.Max(0L, first.DayNumber - (long)days - 1)).ToDateTime(TimeOnly.MinValue);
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
            foreach (var extra in e.RDates)
            {
                Emit(DateOnly.FromDateTime(extra.Value));
            }
        }
    }

    private static void AddTimes(List<CalendarEvent> results, int feed, IcalEvent e, IcalZones zones, Range range, List<IcalEvent> overrides, bool single, IcalBudget budget)
    {
        // Instances and their nominal ends are resolved exactly: a long event can start years before the window.
        DateTimeOffset Instant(DateTime local) => e.Start.Kind == IcalTimeKind.Utc
            ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero)
            : zones.ToInstant(local, e.Start.TzId, exact: true);

        // The event's own start and end are resolved exactly, whatever their year: they give every instance its length.
        var begins = zones.ToInstant(e.Start, exact: true);
        // DTEND gives every instance the first one's exact length. A DURATION's days are nominal: they're added to each
        // instance's wall-clock start, so a P1D event ends at the same time of day even across a clock change.
        var exact = e.End is { } end ? zones.ToInstant(end, exact: true) - begins : (TimeSpan?)null;
        var duration = exact is null ? e.Duration : null;

        DateTimeOffset EndOf(DateTimeOffset at, DateTime local, Func<DateTime, DateTimeOffset> instant)
        {
            // Not capped (the card caps what it draws): the real end is what the API reports and what overlaps the window.
            var ends = duration is { } d ? (d.Days != 0 ? instant(local.AddDays(d.Days)) : at) + d.Exact : at + (exact ?? TimeSpan.Zero);
            return ends < at ? at : ends;
        }

        // An exception keeps the id of the instance it replaces: its RECURRENCE-ID as a moment, not where it moved.
        var identity = !single || e.RecurrenceId is not { } replaced ? null
            : replaced.IsDate ? CalendarEvent.DateText(DateOnly.FromDateTime(replaced.Value))
            : IcalZones.Representable(replaced.Value) ? CalendarEvent.InstantText(zones.ToInstant(replaced, exact: true))
            : null;

        // EXDATEs and replaced instances: those written on the event's own clock (the usual case) are matched by wall-clock
        // time, so no conversion can tell them apart from their instance. Every one is also matched by moment, resolved
        // exactly like the instances, so an RDATE written in another way (in UTC, say) can't bring an excluded, replaced
        // or cancelled instance back. A date-only EXDATE removes that day's instance.
        bool SameClock(IcalTime time) => e.Start.Kind == IcalTimeKind.Local && time.Kind == IcalTimeKind.Local && time.TzId == e.Start.TzId;
        var exceptions = e.ExDates.Where(t => !t.IsDate).Concat(overrides.Select(o => o.RecurrenceId!).Where(t => !t.IsDate)).ToList();
        var skipClock = exceptions.Where(SameClock).Select(t => t.Value).ToHashSet();
        // Only an instance starting between these wall-clock bounds can show (an instance that starts before the window
        // by up to its length still reaches into it), so only exceptions between them need a moment: one far outside
        // can't match anything, and working out its exact moment (its year's zone rules) would be wasted work. A date in
        // the first or last day of the calendar (year 1, 9999) has no moment at every offset. Either way the exception
        // keeps its wall-clock entry.
        var longest = duration is { } nominal ? nominal.Nominal.Duration() + TimeSpan.FromDays(1) : exact ?? TimeSpan.Zero;
        // Wall-clock bounds with two days to spare either way: no zone is more than 14 hours from UTC.
        var earliest = range.From.UtcDateTime.AddDays(-2);
        var from = earliest - (longest < TimeSpan.Zero ? TimeSpan.Zero : longest > earliest - DateTime.MinValue ? earliest - DateTime.MinValue : longest);
        var to = range.To.UtcDateTime.AddDays(2);
        var skipMoments = exceptions
            .Where(t => IcalZones.Representable(t.Value) && t.Value >= from && t.Value <= to)
            .Select(t => MomentOf(zones, t))
            .OfType<DateTimeOffset>()
            .ToHashSet();
        var skipDays = e.ExDates.Where(t => t.IsDate).Select(t => DateOnly.FromDateTime(t.Value)).ToHashSet();
        // An RDATE that repeats DTSTART or a rule's instance is the same instance, shown once.
        var emitted = new HashSet<DateTimeOffset>();

        void Emit(DateTimeOffset at, DateTime local, Func<DateTime, DateTimeOffset> instant, bool sameClock)
        {
            // Starting after the window, it can't reach into it (and its end, near year 9999, needn't be worked out).
            if (at >= range.To)
            {
                return;
            }

            var ends = EndOf(at, local, instant);
            var inside = at < range.To && (ends > at ? ends > range.From : at >= range.From);
            if (inside && !(sameClock && skipClock.Contains(local)) && !skipMoments.Contains(at) && !skipDays.Contains(DateOnly.FromDateTime(local)) &&
                results.Count < MaxOccurrences && emitted.Add(at))
            {
                results.Add(Build(feed, e, CalendarEvent.InstantText(at), ends > at ? CalendarEvent.InstantText(ends) : null, allDay: false, identity));
            }
        }

        var rule = single ? null : e.Rule;
        var occurrences = rule?.Occurrences(e.Start.Value, from, local => PastUntil(rule.Until, local, Instant), budget,
            local => e.Start.Kind == IcalTimeKind.Utc || zones.Exists(local, e.Start.TzId)) ?? [e.Start.Value];
        foreach (var local in occurrences)
        {
            if (local > to || results.Count >= MaxOccurrences)
            {
                break;
            }

            Emit(Instant(local), local, Instant, sameClock: true);
        }

        if (!single)
        {
            foreach (var extra in e.RDates.Where(r => !r.IsDate && IcalZones.Representable(r.Value)))
            {
                Emit(zones.ToInstant(extra, exact: true), extra.Value, local => extra.Kind == IcalTimeKind.Utc
                    ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeSpan.Zero)
                    : zones.ToInstant(local, extra.TzId, exact: true), SameClock(extra));
            }
        }
    }

    /// <summary>
    /// An exception's exact moment, or null when it has none: a feed's own zone can still overflow the calendar near its
    /// end (a change from -14:00 to +14:00 skips 28 hours, more than <see cref="IcalZones.Representable"/> allows for).
    /// Only that exception's moment is lost; its wall-clock entry still applies, and the series stays.
    /// </summary>
    private static DateTimeOffset? MomentOf(IcalZones zones, IcalTime time)
    {
        try
        {
            return zones.ToInstant(time, exact: true);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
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

    /// <summary>An event; its id is a hash of the UID and <paramref name="identity"/> (the instance it stands for), or its start.</summary>
    private static CalendarEvent Build(int feed, IcalEvent e, string start, string? end, bool allDay, string? identity = null)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{e.Uid}|{identity ?? start}")))[..16];
        return new CalendarEvent("ical", "event", $"ical-{feed}-{hash}", e.Title, e.Location, start, allDay, false, true, null, end);
    }

    private static IcalEvent? Event(IcalComponent component)
    {
        // An exception without a DTSTART (as some feeds write a cancelled one) starts at the instance it replaces.
        var recurrenceId = IcalReader.Time(component.First("RECURRENCE-ID"));
        if ((IcalReader.Time(component.First("DTSTART")) ?? recurrenceId) is not { } start)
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
        var uid = Uid(component.First("UID")?.Value) ?? $"{title}|{(component.First("DTSTART") ?? component.First("RECURRENCE-ID"))!.Value}";
        return new IcalEvent(
            uid, title, location, start, end,
            IcalReader.Duration(component.First("DURATION")?.Value),
            component.First("RRULE") is { } rule ? IcalRule.Parse(rule.Value) : null,
            // Not capped here: the feed's size bounds them, and every one is charged to the expansion's budget.
            [.. IcalReader.Times(component.All("EXDATE"))],
            [.. IcalReader.Times(component.All("RDATE"))],
            recurrenceId,
            string.Equals(component.First("STATUS")?.Value.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A UID as written: it's what ties changed instances to their series, so it's never cut like display text. One
    /// longer than <see cref="MaxUidLength"/> is replaced by its hash, which still tells different UIDs apart.
    /// </summary>
    private static string? Uid(string? value)
    {
        var text = value is null ? string.Empty : IcalReader.Text(value);
        return text.Length == 0 ? null
            : text.Length <= MaxUidLength ? text
            : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string? Clean(string? value)
    {
        var text = value is null ? string.Empty : IcalReader.Text(value);
        return text.Length == 0 ? null : text.Length > MaxTextLength ? text[..MaxTextLength].TrimEnd() + "…" : text;
    }
}
