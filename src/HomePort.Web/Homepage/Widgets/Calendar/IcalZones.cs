namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// Turns a feed's wall-clock times into moments. A <c>TZID</c> is looked up as a system time zone (IANA or Windows
/// name; Mozilla-style <c>/prefix/Area/City</c> ids by their longest IANA-looking tail) and otherwise read from the
/// feed's own <c>VTIMEZONE</c> (its <c>STANDARD</c>/<c>DAYLIGHT</c> offsets and yearly <c>BYMONTH</c>/<c>BYDAY</c>
/// rules, which is how Outlook describes its zones). A time without a zone is "floating": it's in the calendar's
/// <c>X-WR-TIMEZONE</c> (the feed's own zone of that name first, then a system one), else in HomePort's time zone. Work
/// on a feed's own zones is charged to the expansion's <see cref="IcalBudget"/>; an offset no clock can have (beyond
/// ±14 hours) drops that part of the zone and marks the feed partial.
/// </summary>
internal sealed class IcalZones
{
    /// <summary>The most STANDARD and DAYLIGHT parts read from one VTIMEZONE, and the most RDATEs from each.</summary>
    public const int MaxObservances = 100;

    public const int MaxDatesPerObservance = 100;

    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    /// <summary>What working out one yearly change costs the budget.</summary>
    private const int OnsetCost = 10;

    /// <summary>
    /// What looking a TZID up among the system's zones costs the budget: a miss is several slow lookups, so a feed gets
    /// a couple of thousand distinct TZIDs at most (real ones use a handful).
    /// </summary>
    private const int LookupCost = 250;

    private readonly Dictionary<string, Zone> _resolved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IcalComponent> _definitions;
    private readonly Zone _floating;
    private readonly int _firstYear;
    private readonly int _lastYear;
    private readonly IcalBudget _budget;

    /// <summary>
    /// The zones of <paramref name="calendar"/>. A feed's own VTIMEZONE rules are worked out for the years
    /// <paramref name="firstYear"/> to <paramref name="lastYear"/> (the window and a margin) and for any time asked for
    /// exactly; for other times (an EXDATE centuries away can't match anything in the window) only its fixed changes
    /// count, which is cheap.
    /// </summary>
    public IcalZones(IcalComponent calendar, TimeZoneInfo home, int firstYear, int lastYear, IcalBudget budget)
    {
        (_firstYear, _lastYear, _budget) = (firstYear, lastYear, budget);
        _definitions = calendar.Children
            .Where(c => c.Name == "VTIMEZONE" && c.First("TZID") is not null)
            .GroupBy(c => c.First("TZID")!.Value.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var named = calendar.First("X-WR-TIMEZONE")?.Value.Trim();
        _floating = named is not null && _definitions.TryGetValue(named, out var own) ? Defined(own)
            : Lookup(named) is { } zone ? FromSystem(zone)
            : FromSystem(home);
    }

    /// <summary>The moment <paramref name="time"/> stands for; <paramref name="exact"/> works out a feed zone's rules whatever the year.</summary>
    public DateTimeOffset ToInstant(IcalTime time, bool exact = false) => time.Kind switch
    {
        IcalTimeKind.Utc => new DateTimeOffset(DateTime.SpecifyKind(time.Value, DateTimeKind.Unspecified), TimeSpan.Zero),
        _ => ToInstant(time.Value, time.TzId, exact),
    };

    /// <summary>The moment the wall-clock <paramref name="local"/> stands for in zone <paramref name="tzid"/> (null: floating).</summary>
    public DateTimeOffset ToInstant(DateTime local, string? tzid, bool exact = false) =>
        ZoneOf(tzid).Instant(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), exact);

    /// <summary>
    /// Whether a wall-clock time is at least a day from either end of the calendar (year 1 and 9999), so it has a moment
    /// at any offset (±14 hours) and with the 6 hours a skipped time looks back. A feed's own zone can skip more (up to
    /// 28 hours), so an exact conversion there may still throw <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    internal static bool Representable(DateTime local) => local >= DateTime.MinValue.AddDays(1) && local <= DateTime.MaxValue.AddDays(-1);

    /// <summary>Whether the wall-clock <paramref name="local"/> happens at all in zone <paramref name="tzid"/>: not in an hour skipped when clocks go forward.</summary>
    public bool Exists(DateTime local, string? tzid) => ZoneOf(tzid).Exists(DateTime.SpecifyKind(local, DateTimeKind.Unspecified));

    private Zone ZoneOf(string? tzid)
    {
        if (tzid is null)
        {
            return _floating;
        }

        if (!_resolved.TryGetValue(tzid, out var zone))
        {
            // Resolved once per TZID for this expansion, misses included.
            zone = Lookup(tzid) is { } system ? FromSystem(system)
                : _definitions.TryGetValue(tzid, out var definition) ? Defined(definition)
                : _floating;
            _resolved[tzid] = zone;
        }

        return zone;
    }

    /// <summary><see cref="Find"/>, paid for from the budget: nothing once it's gone.</summary>
    private TimeZoneInfo? Lookup(string? tzid) => string.IsNullOrWhiteSpace(tzid) || !_budget.Take(LookupCost) ? null : Find(tzid);

    /// <summary>A system time zone for an iCal TZID, or null.</summary>
    internal static TimeZoneInfo? Find(string? tzid)
    {
        var id = tzid?.Trim().Trim('"');
        if (string.IsNullOrEmpty(id) || id.Length > 100)
        {
            return null;
        }

        // The whole id, then its last three and last two parts: an IANA name has at most three, so
        // /mozilla.org/x/America/Argentina/Buenos_Aires finds America/Argentina/Buenos_Aires.
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> candidates = [id, .. parts.Length > 3 ? [string.Join('/', parts[^3..])] : Array.Empty<string>(), .. parts.Length > 2 ? [string.Join('/', parts[^2..])] : Array.Empty<string>()];
        foreach (var candidate in candidates)
        {
            if (TryFind(candidate) is { } zone)
            {
                return zone;
            }

            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(candidate, out var iana) && TryFind(iana) is { } fromWindows)
            {
                return fromWindows;
            }

            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(candidate, out var windows) && TryFind(windows) is { } fromIana)
            {
                return fromIana;
            }
        }

        return null;
    }

    private static TimeZoneInfo? TryFind(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;

    /// <summary>
    /// A wall-clock time the clocks skip (spring forward) is read with the offset from before the change, so it lands
    /// as far past the change as it is past its start whatever the change's length (30 minutes on Lord Howe Island); a
    /// repeated one takes the earlier moment.
    /// </summary>
    private static Zone FromSystem(TimeZoneInfo zone) => new(
        (local, _) =>
        {
            var offset = zone.IsInvalidTime(local) ? zone.GetUtcOffset(local.AddHours(-6))
                : zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max()
                : zone.GetUtcOffset(local);
            return new DateTimeOffset(local, offset);
        },
        local => !zone.IsInvalidTime(local));

    /// <summary>A VTIMEZONE's offset at a wall-clock time: the latest of its observances to have started by then.</summary>
    private Zone Defined(IcalComponent definition)
    {
        var parts = definition.Children.Where(c => c.Name is "STANDARD" or "DAYLIGHT").Take(MaxObservances + 1).ToList();
        if (parts.Count > MaxObservances)
        {
            // More parts than are read: the zone may be wrong somewhere, so the feed says it's partial.
            _budget.MarkCut();
            parts.RemoveAt(MaxObservances);
        }

        if (!_budget.Take(parts.Count))
        {
            return Utc;
        }

        var observances = parts.Select(Observance).OfType<ZoneObservance>().ToList();
        if (observances.Count == 0 || !_budget.Take(observances.Sum(o => o.Dates.Count)))
        {
            return Utc;
        }

        // The fixed changes (each part's start and its RDATEs) are sorted once; the yearly rules' changes are worked out
        // once per year asked for. Every conversion is then one or two binary searches.
        var earliest = observances.MinBy(o => o.Start)!;
        Change[] fixedChanges = [.. observances.SelectMany(o => o.Dates.Prepend(o.Start).Select(onset => new Change(onset, o.OffsetFrom, o.OffsetTo))).OrderBy(c => c.Onset)];
        var (firstYear, lastYear, budget) = (_firstYear, _lastYear, _budget);
        var years = new Dictionary<int, Change[]>();

        Change? ChangeAt(DateTime local, bool exact)
        {
            var latest = Latest(fixedChanges, local);
            if (!exact && (local.Year < firstYear || local.Year > lastYear))
            {
                return latest;
            }

            if (!years.TryGetValue(local.Year, out var ruled))
            {
                // Two onsets per observance at most, each a few steps of month arithmetic; when the budget's gone, the
                // fixed changes have to do.
                ruled = budget.Take(observances.Count * 2 * OnsetCost)
                    ? [.. observances.SelectMany(o => o.RuleOnsets(local.Year).Select(onset => new Change(onset, o.OffsetFrom, o.OffsetTo))).OrderBy(c => c.Onset)]
                    : [];
                years[local.Year] = ruled;
            }

            return Latest(ruled, local) is { } byRule && (latest is null || byRule.Onset >= latest.Onset) ? byRule : latest;
        }

        return new Zone(
            // Inside a change that skips time (clocks forward), the offset from before it, as for system zones.
            (local, exact) => new DateTimeOffset(local, ChangeAt(local, exact) is not { } change ? earliest.OffsetFrom
                : change.OffsetTo > change.OffsetFrom && local < change.Onset + (change.OffsetTo - change.OffsetFrom) ? change.OffsetFrom
                : change.OffsetTo),
            local => ChangeAt(local, exact: true) is not { } change || change.OffsetTo <= change.OffsetFrom || local >= change.Onset + (change.OffsetTo - change.OffsetFrom));
    }

    private static Zone Utc { get; } = new((local, _) => new DateTimeOffset(local, TimeSpan.Zero), _ => true);

    /// <summary>The last change at or before <paramref name="local"/> in a sorted list, or null.</summary>
    private static Change? Latest(Change[] changes, DateTime local)
    {
        var (low, high, found) = (0, changes.Length - 1, -1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (changes[middle].Onset <= local)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found >= 0 ? changes[found] : null;
    }

    private ZoneObservance? Observance(IcalComponent component)
    {
        var toText = component.First("TZOFFSETTO")?.Value;
        var to = Offset(toText);
        if (toText is not null && to is null)
        {
            // An offset no clock can have now (or can't be read): this part of the zone is left out.
            _budget.MarkCut();
        }

        // TZOFFSETFROM only matters before the first change, and real histories start from local mean times beyond
        // ±14 hours (Juneau's +15:02:19), so it's brought within range rather than refused.
        var from = RawOffset(component.First("TZOFFSETFROM")?.Value) is { } raw ? (raw > MaxOffset ? MaxOffset : raw < -MaxOffset ? -MaxOffset : raw) : (TimeSpan?)null;

        if (IcalReader.Time(component.First("DTSTART")) is not { } start || to is null)
        {
            return null;
        }

        var rule = component.First("RRULE") is { } rrule ? IcalRule.Parse(rrule.Value) : null;
        var dates = IcalReader.Times(component.All("RDATE")).Take(MaxDatesPerObservance + 1).Select(d => d.Value).ToList();
        if (dates.Count > MaxDatesPerObservance)
        {
            _budget.MarkCut();
            dates.RemoveAt(MaxDatesPerObservance);
        }

        var yearly = rule is { Supported: true, Frequency: IcalFrequency.Yearly } ? rule : null;
        return new ZoneObservance(start.Value, from ?? to.Value, to.Value, yearly, dates, yearly is { Count: { } count } ? Counted(start.Value, yearly, count) : null);
    }

    /// <summary>
    /// The changes a yearly rule with COUNT makes: its start and then each year's change that happens, COUNT in all (a
    /// rule for 29 February changes in leap years only, so COUNT=2 from 2024 means 2024 and 2028). Each year looked at
    /// costs the budget; when it's gone, the changes found so far are kept.
    /// </summary>
    private List<DateTime> Counted(DateTime start, IcalRule rule, int count)
    {
        var changes = new List<DateTime> { start };
        for (long year = start.Year; changes.Count < count && year <= 9998 && (rule.Until is null || year <= rule.Until.Value.Year); year += rule.Interval)
        {
            if (!_budget.Take(OnsetCost))
            {
                break;
            }

            if (rule.YearlyOnset(start, (int)year) is { } onset && onset > start && (rule.Until is null || onset <= rule.Until.Value.AddDays(1)))
            {
                changes.Add(onset);
            }
        }

        return changes;
    }

    /// <summary>A UTC offset such as <c>-0500</c> or <c>+053000</c>, within the ±14 hours a clock can be off UTC.</summary>
    internal static TimeSpan? Offset(string? value) => RawOffset(value) is { } offset && offset.Duration() <= MaxOffset ? offset : null;

    /// <summary>A UTC offset as written (seconds ignored), however large; null when it can't be read.</summary>
    private static TimeSpan? RawOffset(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length is not (5 or 7) || text[0] is not ('+' or '-') || !text[1..].All(char.IsAsciiDigit))
        {
            return null;
        }

        var hours = int.Parse(text[1..3], System.Globalization.CultureInfo.InvariantCulture);
        var minutes = int.Parse(text[3..5], System.Globalization.CultureInfo.InvariantCulture);
        var offset = new TimeSpan(hours, minutes, 0);
        return minutes > 59 || hours > 23 ? null : text[0] == '-' ? -offset : offset;
    }

    /// <summary>
    /// The last two of <paramref name="changes"/> (in ascending order) in or before <paramref name="lastYear"/>, found by
    /// binary search so a long COUNT list costs a few reads per lookup, not one per change.
    /// </summary>
    internal static IEnumerable<DateTime> LatestTwo(IReadOnlyList<DateTime> changes, long lastYear)
    {
        int low = 0, high = changes.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (changes[middle].Year <= lastYear)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        // low is now the number of changes in or before lastYear.
        for (var i = Math.Max(0, low - 2); i < low; i++)
        {
            yield return changes[i];
        }
    }

    /// <summary>A zone: the moment a wall-clock time stands for (exactly, or roughly far from the window) and whether it exists.</summary>
    private sealed record Zone(Func<DateTime, bool, DateTimeOffset> Instant, Func<DateTime, bool> Exists);

    /// <summary>A change of offset at a wall-clock time (as it was before the change).</summary>
    private sealed record Change(DateTime Onset, TimeSpan OffsetFrom, TimeSpan OffsetTo);

    /// <summary>A STANDARD or DAYLIGHT part; <see cref="Counted"/> lists a COUNT rule's changes, worked out once.</summary>
    private sealed record ZoneObservance(DateTime Start, TimeSpan OffsetFrom, TimeSpan OffsetTo, IcalRule? Rule, IReadOnlyList<DateTime> Dates, IReadOnlyList<DateTime>? Counted)
    {
        /// <summary>
        /// The rule's changes that can be the latest one at some moment of <paramref name="year"/>: its last change in or
        /// before that year and the one before it. The rule changes every INTERVAL years from its start until UNTIL, or
        /// as listed in <see cref="Counted"/> when it has a COUNT.
        /// </summary>
        public IEnumerable<DateTime> RuleOnsets(int year)
        {
            if (Rule is null || Start.Year > year)
            {
                yield break;
            }

            long lastYear = Rule.Until is { } until ? Math.Min(year, until.Value.Year) : year;
            if (Counted is not null)
            {
                foreach (var change in LatestTwo(Counted, lastYear))
                {
                    yield return change;
                }

                yield break;
            }

            // The last year of the rule's own in range, and the one before it.
            var latest = Start.Year + (lastYear - Start.Year) / Rule.Interval * Rule.Interval;
            foreach (var y in new[] { latest - Rule.Interval, latest }.Where(y => y >= Start.Year && y <= 9998))
            {
                if (Rule.YearlyOnset(Start, (int)y) is { } onset && onset >= Start && (Rule.Until is null || onset <= Rule.Until.Value.AddDays(1)))
                {
                    yield return onset;
                }
            }
        }
    }
}