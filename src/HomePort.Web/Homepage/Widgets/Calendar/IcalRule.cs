using System.Globalization;

namespace HomePort.Web.Homepage.Widgets.Calendar;

internal enum IcalFrequency
{
    Daily,
    Weekly,
    Monthly,
    Yearly,
}

/// <summary>
/// An RRULE, the basics of RFC 5545 §3.3.10: <c>FREQ</c> DAILY, WEEKLY, MONTHLY or YEARLY with <c>INTERVAL</c>,
/// <c>COUNT</c>, <c>UNTIL</c>, <c>BYDAY</c> (with an ordinal such as <c>2TU</c> or <c>-1FR</c> for MONTHLY, and for
/// YEARLY with <c>BYMONTH</c>), <c>BYMONTHDAY</c> (negative counts from the end), <c>BYMONTH</c> and <c>WKST</c>.
/// A rule with anything else (<c>BYSETPOS</c>, <c>BYWEEKNO</c>, <c>BYYEARDAY</c>, <c>BYHOUR</c>..., HOURLY and finer)
/// isn't <see cref="Supported"/>: the event then shows its first occurrence only, rather than guessed ones.
/// </summary>
internal sealed record IcalRule(
    IcalFrequency Frequency, int Interval, int? Count, IcalTime? Until,
    IReadOnlyList<(int Ordinal, DayOfWeek Day)> ByDay, IReadOnlyList<int> ByMonthDay, IReadOnlyList<int> ByMonth,
    DayOfWeek WeekStart, bool Supported)
{
    /// <summary>The most periods (days, weeks, months, years) one rule is stepped through.</summary>
    public const int MaxPeriods = 10_000;

    /// <summary>
    /// With COUNT the rule has to be walked from its first instance; when getting from there to the window would take
    /// more than this many periods and candidate days, the rule counts as not supported (first instance only).
    /// </summary>
    public const int MaxCountWalk = 20_000;

    /// <summary>
    /// A rule whose periods keep giving no day (filters that never meet) stops after this many in a row, once
    /// <see cref="MaxEmptyYears"/> have also gone by without a day: a leap day is up to eight years apart.
    /// </summary>
    public const int MaxEmptyPeriods = 1_000;

    public const int MaxEmptyYears = 8;

    private static readonly IcalRule Unsupported = new(IcalFrequency.Daily, 1, null, null, [], [], [], DayOfWeek.Monday, false);

    public static IcalRule Parse(string value)
    {
        var parts = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0].ToUpperInvariant(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First()[1].Trim(), StringComparer.Ordinal);
        IcalFrequency? frequency = parts.GetValueOrDefault("FREQ")?.ToUpperInvariant() switch
        {
            "DAILY" => IcalFrequency.Daily,
            "WEEKLY" => IcalFrequency.Weekly,
            "MONTHLY" => IcalFrequency.Monthly,
            "YEARLY" => IcalFrequency.Yearly,
            _ => null,
        };
        if (frequency is not { } freq)
        {
            return Unsupported;
        }

        var supported = parts.Keys.All(key => key is "FREQ" or "INTERVAL" or "COUNT" or "UNTIL" or "BYDAY" or "BYMONTHDAY" or "BYMONTH" or "WKST");
        // A COUNT or INTERVAL that's there but can't be read makes the rule unsupported (first instance only), never
        // "no COUNT" (endless) or "every period".
        var interval = Number(parts.GetValueOrDefault("INTERVAL")) ?? 1;
        var count = Number(parts.GetValueOrDefault("COUNT"));
        supported &= (!parts.ContainsKey("INTERVAL") || Number(parts["INTERVAL"]) is not null) && (!parts.ContainsKey("COUNT") || count is not null);
        var until = parts.TryGetValue("UNTIL", out var untilText) ? IcalReader.Time(untilText, null, false) : null;
        // Repeats are dropped; a list longer than any real one could be (53 weekdays with ordinals, 31 month days, 12
        // months) makes the rule unsupported rather than expensive.
        var byDay = ReadList(parts.GetValueOrDefault("BYDAY"), Weekday, 53);
        var byMonthDay = ReadList(parts.GetValueOrDefault("BYMONTHDAY"), text => Number(text, allowNegative: true) is { } day and >= -31 and <= 31 and not 0 ? day : (int?)null, 31);
        var byMonth = ReadList(parts.GetValueOrDefault("BYMONTH"), text => Number(text) is { } month and >= 1 and <= 12 ? month : (int?)null, 12);
        var weekStart = parts.TryGetValue("WKST", out var wkst) && Weekday(wkst) is { Ordinal: 0 } start ? start.Day : DayOfWeek.Monday;

        supported &= interval is > 0 and <= 1000 && count is null or > 0 && (!parts.ContainsKey("UNTIL") || until is not null) &&
            byDay is not null && byMonthDay is not null && byMonth is not null &&
            // An ordinal day only means something within a month here; across a whole year it's left out.
            (byDay.All(d => d.Ordinal == 0) || freq == IcalFrequency.Monthly || (freq == IcalFrequency.Yearly && byMonth.Count > 0)) &&
            byDay.All(d => d.Ordinal is >= -5 and <= 5);
        return new IcalRule(freq, Math.Clamp(interval, 1, 1000), count, until, byDay ?? [], byMonthDay ?? [], byMonth ?? [], weekStart, supported);
    }

    /// <summary>
    /// The wall-clock starts this rule gives for an event starting at <paramref name="start"/>, in order, beginning with
    /// <paramref name="start"/> itself (always the first instance). Without COUNT it skips ahead to just before
    /// <paramref name="from"/>; it stops at <c>COUNT</c>, when <paramref name="pastUntil"/> says so, after
    /// <see cref="MaxPeriods"/>, or when <paramref name="budget"/> runs out (each period and candidate day costs one).
    /// A COUNT rule that would need more than <see cref="MaxCountWalk"/> to reach <paramref name="from"/> gives its first
    /// instance only. Times for which <paramref name="exists"/> says no (an hour skipped when clocks go forward) are
    /// left out without counting. The caller stops reading once it's past what it needs.
    /// </summary>
    public IEnumerable<DateTime> Occurrences(DateTime start, DateTime from, Func<DateTime, bool> pastUntil, IcalBudget budget, Func<DateTime, bool>? exists = null)
    {
        yield return start;
        var emitted = 1;
        if (!Supported || emitted >= Count)
        {
            yield break;
        }

        // With COUNT the walk starts at the first instance. A short COUNT is simply walked (it's bounded by itself, the
        // budget and the empty-period stop). A long one that would take too long to reach the window either finished
        // before it (nothing more to show) or is cut: only the first instance is shown and the feed counts as partial.
        if (Count is { } count && (long)count * DaysPerPeriod > MaxCountWalk || Count >= MaxPeriods)
        {
            var toWindow = FirstUsefulPeriod(start, from);
            if (toWindow >= MaxPeriods - 1 || toWindow * DaysPerPeriod > MaxCountWalk)
            {
                if (!(OneDayEveryPeriod(start) && Count - 1 < toWindow))
                {
                    budget.MarkCut();
                }

                yield break;
            }
        }

        var first = Count is null ? FirstUsefulPeriod(start, from) : 0;
        var cost = PeriodCost;
        var empty = 0;
        var lastDay = PeriodStart(start, first) is { } firstPeriod && firstPeriod > start.Date ? firstPeriod : start.Date;
        for (var k = first; k < first + MaxPeriods; k++)
        {
            // A period costs what building its candidate days does, whether or not any come out.
            if (!budget.Take(cost))
            {
                yield break;
            }

            var any = false;
            foreach (var day in PeriodDays(start, k))
            {
                if (!budget.Take())
                {
                    yield break;
                }

                any = true;
                lastDay = day;
                var at = day + start.TimeOfDay;
                // A time the clocks skip (spring forward) isn't an instance and doesn't count towards COUNT.
                if (at <= start || (exists is not null && !exists(at)))
                {
                    continue;
                }

                if (pastUntil(at))
                {
                    yield break;
                }

                yield return at;
                if (++emitted >= Count)
                {
                    yield break;
                }
            }

            empty = any ? 0 : empty + 1;
            if (!any && PeriodStart(start, k) is null)
            {
                yield break;
            }

            if (empty >= MaxEmptyPeriods && PeriodStart(start, k) is { } quiet && lastDay.Year <= 9998 - MaxEmptyYears && quiet > lastDay.AddYears(MaxEmptyYears))
            {
                budget.MarkCut();
                yield break;
            }
        }

        // Every period was stepped through and the caller still wanted more.
        budget.MarkCut();
    }

    /// <summary>For a VTIMEZONE observance: when, in <paramref name="year"/>, its yearly change happens.</summary>
    public DateTime? YearlyOnset(DateTime start, int year)
    {
        if (year is < 1 or > 9998)
        {
            return null;
        }

        // The first day BYDAY and BYMONTHDAY agree on (BYDAY=SU;BYMONTHDAY=8,...,14 is the second Sunday).
        var month = ByMonth.Count > 0 ? ByMonth[0] : start.Month;
        var days = MonthDays(new DateTime(year, month, 1), start).ToList();
        return days.Count > 0 ? days[0] + start.TimeOfDay : null;
    }

    /// <summary>Whether every period gives exactly one day (no BY filters, and a day every month or year has).</summary>
    private bool OneDayEveryPeriod(DateTime start) =>
        ByDay.Count == 0 && ByMonthDay.Count == 0 && ByMonth.Count == 0 && Frequency switch
        {
            IcalFrequency.Daily or IcalFrequency.Weekly => true,
            IcalFrequency.Monthly => start.Day <= 28,
            _ => !(start.Month == 2 && start.Day == 29),
        };

    /// <summary>At most how many candidate days one period has.</summary>
    private long DaysPerPeriod => Frequency switch
    {
        IcalFrequency.Daily => 1,
        IcalFrequency.Weekly => ByDay.Count > 0 ? ByDay.Select(d => d.Day).Distinct().Count() : ByMonthDay.Count > 0 ? 7 : 1,
        IcalFrequency.Monthly => ByMonthDay.Count > 0 || ByDay.Count > 0 ? 31 : 1,
        _ => (ByMonth.Count > 0 ? ByMonth.Count : ByMonthDay.Count > 0 || ByDay.Count > 0 ? 12 : 1) * (ByMonthDay.Count > 0 || ByDay.Count > 0 ? 31 : 1),
    };

    /// <summary>
    /// What building one period's candidate days costs: per month looked at, each BYDAY (a few steps each) and
    /// BYMONTHDAY entry; at least one.
    /// </summary>
    private int PeriodCost
    {
        get
        {
            var perMonth = 1 + ByDay.Count * 5 + ByMonthDay.Count;
            return Frequency switch
            {
                IcalFrequency.Daily => 1,
                IcalFrequency.Weekly => 1 + ByDay.Count + ByMonthDay.Count,
                IcalFrequency.Monthly => perMonth,
                _ => perMonth * (ByMonth.Count > 0 ? ByMonth.Count : ByMonthDay.Count > 0 || ByDay.Count > 0 ? 12 : 1),
            };
        }
    }

    private long FirstUsefulPeriod(DateTime start, DateTime from)
    {
        if (from <= start)
        {
            return 0;
        }

        var days = (from - start).Days;
        long periods = Frequency switch
        {
            IcalFrequency.Daily => days / Interval,
            IcalFrequency.Weekly => days / (7L * Interval),
            IcalFrequency.Monthly => ((from.Year - start.Year) * 12L + from.Month - start.Month) / Interval,
            _ => (from.Year - start.Year) / (long)Interval,
        };
        return Math.Max(0, periods - 1);
    }

    /// <summary>The first day of period <paramref name="k"/>, or null when it's beyond the calendar's range.</summary>
    private DateTime? PeriodStart(DateTime start, long k)
    {
        var steps = k * Interval;
        var date = start.Date;
        var week = StartOfWeek(date);
        var room = (new DateTime(9998, 1, 1) - date).TotalDays;
        return Frequency switch
        {
            IcalFrequency.Daily => steps < room ? date.AddDays(steps) : null,
            IcalFrequency.Weekly => steps * 7 < room - 7 ? week.AddDays(steps * 7) : null,
            IcalFrequency.Monthly => steps < (9998 - date.Year) * 12L ? new DateTime(date.Year, date.Month, 1).AddMonths((int)steps) : null,
            _ => date.Year + steps < 9998 ? new DateTime((int)(date.Year + steps), 1, 1) : null,
        };
    }

    /// <summary>The days of period <paramref name="k"/> that match the rule's filters, in order.</summary>
    private IEnumerable<DateTime> PeriodDays(DateTime start, long k)
    {
        if (PeriodStart(start, k) is not { } period)
        {
            yield break;
        }

        switch (Frequency)
        {
            case IcalFrequency.Daily:
                if ((ByMonth.Count == 0 || ByMonth.Contains(period.Month)) &&
                    (ByMonthDay.Count == 0 || ByMonthDay.Any(d => MonthDay(new DateTime(period.Year, period.Month, 1), d) == period)) &&
                    (ByDay.Count == 0 || ByDay.Any(d => d.Day == period.DayOfWeek)))
                {
                    yield return period;
                }

                break;
            case IcalFrequency.Weekly:
                // With BYMONTHDAY and no BYDAY every day of the week is a candidate (as python-dateutil reads it).
                var weekdays = ByDay.Count > 0 ? ByDay.Select(d => d.Day).Distinct() : ByMonthDay.Count > 0 ? Enum.GetValues<DayOfWeek>() : [start.DayOfWeek];
                foreach (var offset in weekdays.Select(day => ((int)day - (int)WeekStart + 7) % 7).Order())
                {
                    var day = period.AddDays(offset);
                    if ((ByMonth.Count == 0 || ByMonth.Contains(day.Month)) &&
                        (ByMonthDay.Count == 0 || ByMonthDay.Any(d => MonthDay(new DateTime(day.Year, day.Month, 1), d) == day)))
                    {
                        yield return day;
                    }
                }

                break;
            case IcalFrequency.Monthly:
                if (ByMonth.Count == 0 || ByMonth.Contains(period.Month))
                {
                    foreach (var day in MonthDays(period, start))
                    {
                        yield return day;
                    }
                }

                break;
            default:
                var months = ByMonth.Count > 0 ? ByMonth.Distinct().Order()
                    : ByMonthDay.Count > 0 || ByDay.Count > 0 ? Enumerable.Range(1, 12)
                    : [start.Month];
                foreach (var month in months)
                {
                    foreach (var day in MonthDays(new DateTime(period.Year, month, 1), start))
                    {
                        yield return day;
                    }
                }

                break;
        }
    }

    /// <summary>The days in the month starting <paramref name="first"/> that BYMONTHDAY and BYDAY pick (both: the days both pick).</summary>
    private IEnumerable<DateTime> MonthDays(DateTime first, DateTime start)
    {
        if (ByMonthDay.Count == 0 && ByDay.Count == 0)
        {
            return MonthDay(first, start.Day) is { } same ? [same] : [];
        }

        IEnumerable<DateTime>? byMonthDay = ByMonthDay.Count > 0 ? ByMonthDay.Select(d => MonthDay(first, d)).OfType<DateTime>() : null;
        IEnumerable<DateTime>? byDay = ByDay.Count > 0 ? ByDay.SelectMany(d => Weekdays(first, d.Ordinal, d.Day)) : null;
        var days = byMonthDay is not null && byDay is not null ? byMonthDay.Intersect(byDay) : byMonthDay ?? byDay!;
        return days.Distinct().Order();
    }

    /// <summary>Every <paramref name="day"/> of the month starting <paramref name="first"/>, or only the <paramref name="ordinal"/>th one.</summary>
    private static IEnumerable<DateTime> Weekdays(DateTime first, int ordinal, DayOfWeek day)
    {
        if (ordinal != 0)
        {
            return NthWeekday(first, ordinal, day) is { } nth ? [nth] : [];
        }

        var firstMatch = first.AddDays(((int)day - (int)first.DayOfWeek + 7) % 7);
        return Enumerable.Range(0, 5).Select(i => firstMatch.AddDays(7 * i)).Where(date => date.Month == first.Month);
    }

    /// <summary>Day <paramref name="day"/> of the month starting <paramref name="first"/> (negative from the end), or null when the month is too short.</summary>
    private static DateTime? MonthDay(DateTime first, int day)
    {
        var length = DateTime.DaysInMonth(first.Year, first.Month);
        var index = day > 0 ? day : length + day + 1;
        return index >= 1 && index <= length ? first.AddDays(index - 1) : null;
    }

    /// <summary>The <paramref name="ordinal"/>th <paramref name="day"/> of the month (negative from the end), or null.</summary>
    private static DateTime? NthWeekday(DateTime first, int ordinal, DayOfWeek day)
    {
        var length = DateTime.DaysInMonth(first.Year, first.Month);
        if (ordinal > 0)
        {
            var date = first.AddDays(((int)day - (int)first.DayOfWeek + 7) % 7 + (ordinal - 1) * 7);
            return date.Month == first.Month ? date : null;
        }

        var last = first.AddDays(length - 1);
        var back = last.AddDays(-(((int)last.DayOfWeek - (int)day + 7) % 7) + (ordinal + 1) * 7);
        return back.Month == first.Month ? back : null;
    }

    private DateTime StartOfWeek(DateTime date) => date.AddDays(-(((int)date.DayOfWeek - (int)WeekStart + 7) % 7));

    private static int? Number(string? text, bool allowNegative = false) =>
        int.TryParse(text, allowNegative ? NumberStyles.AllowLeadingSign : NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>A comma list where every entry must read and at most <paramref name="max"/> differ, repeats dropped; null otherwise.</summary>
    private static List<T>? ReadList<T>(string? text, Func<string, T?> read, int max)
        where T : struct
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var values = new List<T>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries))
        {
            if (read(part) is not { } value)
            {
                return null;
            }

            if (!values.Contains(value))
            {
                if (values.Count >= max)
                {
                    return null;
                }

                values.Add(value);
            }
        }

        return values;
    }

    private static (int Ordinal, DayOfWeek Day)? Weekday(string text)
    {
        if (text.Length < 2)
        {
            return null;
        }

        DayOfWeek? day = text[^2..].ToUpperInvariant() switch
        {
            "SU" => DayOfWeek.Sunday,
            "MO" => DayOfWeek.Monday,
            "TU" => DayOfWeek.Tuesday,
            "WE" => DayOfWeek.Wednesday,
            "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday,
            "SA" => DayOfWeek.Saturday,
            _ => null,
        };
        var prefix = text[..^2];
        var ordinal = prefix.Length == 0 ? 0 : Number(prefix, allowNegative: true);
        return day is { } weekday && ordinal is { } n ? (n, weekday) : null;
    }
}
