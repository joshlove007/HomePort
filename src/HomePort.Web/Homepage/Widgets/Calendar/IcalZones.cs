namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// Turns a feed's wall-clock times into moments. A <c>TZID</c> is looked up as a system time zone (IANA or Windows
/// name; Mozilla-style <c>/prefix/Area/City</c> ids by their last part) and otherwise read from the feed's own
/// <c>VTIMEZONE</c> (its <c>STANDARD</c>/<c>DAYLIGHT</c> offsets and yearly <c>BYMONTH</c>/<c>BYDAY</c> rules, which
/// is how Outlook describes its zones). A time without a zone is "floating": it's in the calendar's
/// <c>X-WR-TIMEZONE</c> when that's a known zone, else in HomePort's time zone.
/// </summary>
internal sealed class IcalZones
{
    private readonly Dictionary<string, Func<DateTime, DateTimeOffset>> _resolved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IcalComponent> _definitions;
    private readonly Func<DateTime, DateTimeOffset> _floating;

    public IcalZones(IcalComponent calendar, TimeZoneInfo home)
    {
        _definitions = calendar.Children
            .Where(c => c.Name == "VTIMEZONE" && c.First("TZID") is not null)
            .GroupBy(c => c.First("TZID")!.Value.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var named = calendar.First("X-WR-TIMEZONE")?.Value.Trim();
        _floating = Find(named) is { } zone ? Converter(zone) : Converter(home);
    }

    /// <summary>The moment <paramref name="time"/> stands for.</summary>
    public DateTimeOffset ToInstant(IcalTime time) => time.Kind switch
    {
        IcalTimeKind.Utc => new DateTimeOffset(DateTime.SpecifyKind(time.Value, DateTimeKind.Unspecified), TimeSpan.Zero),
        _ => ToInstant(time.Value, time.TzId),
    };

    /// <summary>The moment the wall-clock <paramref name="local"/> stands for in zone <paramref name="tzid"/> (null: floating).</summary>
    public DateTimeOffset ToInstant(DateTime local, string? tzid)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tzid is null)
        {
            return _floating(local);
        }

        if (!_resolved.TryGetValue(tzid, out var convert))
        {
            convert = Find(tzid) is { } zone ? Converter(zone)
                : _definitions.TryGetValue(tzid, out var definition) ? Defined(definition)
                : _floating;
            _resolved[tzid] = convert;
        }

        return convert(local);
    }

    /// <summary>A system time zone for an iCal TZID, or null.</summary>
    internal static TimeZoneInfo? Find(string? tzid)
    {
        var id = tzid?.Trim().Trim('"');
        if (string.IsNullOrEmpty(id) || id.Length > 100)
        {
            return null;
        }

        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] candidates = parts.Length > 2 ? [id, string.Join('/', parts[^2..])] : [id];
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

    /// <summary>A wall-clock time in a skipped hour (spring forward) moves on by the hour; a repeated one takes the earlier moment.</summary>
    private static Func<DateTime, DateTimeOffset> Converter(TimeZoneInfo zone) => local =>
    {
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    };

    /// <summary>A VTIMEZONE's offset at a wall-clock time: the latest of its observances to have started by then.</summary>
    private static Func<DateTime, DateTimeOffset> Defined(IcalComponent definition)
    {
        var observances = definition.Children
            .Where(c => c.Name is "STANDARD" or "DAYLIGHT")
            .Select(Observance)
            .OfType<ZoneObservance>()
            .ToList();
        if (observances.Count == 0)
        {
            return local => new DateTimeOffset(local, TimeSpan.Zero);
        }

        var earliest = observances.MinBy(o => o.Start)!;
        return local =>
        {
            var current = observances
                .Select(o => (Observance: o, Onset: o.LastOnset(local)))
                .Where(o => o.Onset is not null)
                .MaxBy(o => o.Onset);
            var offset = current.Observance?.OffsetTo ?? earliest.OffsetFrom;
            return new DateTimeOffset(local, offset);
        };
    }

    private static ZoneObservance? Observance(IcalComponent component)
    {
        if (IcalReader.Time(component.First("DTSTART")) is not { } start ||
            Offset(component.First("TZOFFSETTO")?.Value) is not { } to)
        {
            return null;
        }

        var from = Offset(component.First("TZOFFSETFROM")?.Value) ?? to;
        var rule = component.First("RRULE") is { } rrule ? IcalRule.Parse(rrule.Value) : null;
        var dates = IcalReader.Times(component.All("RDATE")).Select(d => d.Value).ToList();
        return new ZoneObservance(start.Value, from, to, rule is { Supported: true, Frequency: IcalFrequency.Yearly } ? rule : null, dates);
    }

    /// <summary>A UTC offset such as <c>-0500</c> or <c>+053000</c>.</summary>
    internal static TimeSpan? Offset(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length is not (5 or 7) || text[0] is not ('+' or '-') || !text[1..].All(char.IsAsciiDigit))
        {
            return null;
        }

        var hours = int.Parse(text[1..3], System.Globalization.CultureInfo.InvariantCulture);
        var minutes = int.Parse(text[3..5], System.Globalization.CultureInfo.InvariantCulture);
        var offset = new TimeSpan(hours, minutes, 0);
        return hours > 18 || minutes > 59 ? null : text[0] == '-' ? -offset : offset;
    }

    private sealed record ZoneObservance(DateTime Start, TimeSpan OffsetFrom, TimeSpan OffsetTo, IcalRule? Rule, IReadOnlyList<DateTime> Dates)
    {
        /// <summary>When this observance last began at or before <paramref name="local"/> (wall-clock, before the change), or null.</summary>
        public DateTime? LastOnset(DateTime local)
        {
            if (local < Start)
            {
                return null;
            }

            DateTime? last = Dates.Where(d => d <= local).Select(d => (DateTime?)d).Max();
            if (Rule is null)
            {
                return Max(last, Start);
            }

            for (var year = local.Year; year >= Math.Max(Start.Year, local.Year - 1); year--)
            {
                if (Rule.YearlyOnset(Start, year) is { } onset && onset <= local && onset >= Start &&
                    (Rule.Until is null || onset <= Rule.Until.Value.AddDays(1)))
                {
                    return Max(last, onset);
                }
            }

            // No onset in the last two years: the rule ended (UNTIL), so its last one counts if it was before local.
            return Max(last, Start);
        }

        private static DateTime? Max(DateTime? a, DateTime b) => a is { } value && value > b ? value : b;
    }
}
