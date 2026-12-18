using System.Globalization;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// A classic five-field cron expression (minute, hour, day of month, month, day of week) with <c>*</c>, numbers, ranges
/// (<c>1-5</c>), steps (<c>*/15</c>, <c>0-30/10</c>, <c>5/10</c>), lists (<c>1,15</c>) and English month and day names.
/// As in cron, when both day fields are restricted (neither starts with <c>*</c>) either one matching is enough;
/// otherwise both must match, so <c>*/2</c> in one of them still restricts. Sunday is 0 or 7.
/// </summary>
internal sealed class CronExpression
{
    private static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    // Far enough for any real schedule; an impossible date (February 30) gives up instead of looping forever.
    private const int SearchYears = 5;

    private readonly bool[] _minutes = new bool[60];
    private readonly bool[] _hours = new bool[24];
    private readonly bool[] _days = new bool[32];
    private readonly bool[] _months = new bool[13];
    private readonly bool[] _weekdays = new bool[8];
    private bool _dayStartsWithStar;
    private bool _weekdayStartsWithStar;

    private CronExpression()
    {
    }

    public static bool TryParse(string? text, out CronExpression cron)
    {
        cron = new CronExpression();
        var fields = (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5 ||
            !Fill(fields[0], cron._minutes, 0, 59, null) ||
            !Fill(fields[1], cron._hours, 0, 23, null) ||
            !Fill(fields[2], cron._days, 1, 31, null) ||
            !Fill(fields[3], cron._months, 1, 12, MonthNames) ||
            !Fill(fields[4], cron._weekdays, 0, 7, DayNames))
        {
            return false;
        }

        cron._weekdays[0] |= cron._weekdays[7];
        cron._dayStartsWithStar = fields[2].StartsWith('*');
        cron._weekdayStartsWithStar = fields[4].StartsWith('*');
        return true;
    }

    /// <summary>
    /// The first time strictly after <paramref name="after"/> the expression matches in <paramref name="zone"/>, or null if
    /// none within a few years. It walks real time, so when clocks go back each pass of the repeated hours counts (a
    /// match there runs once per pass), and a local time skipped when they go forward never matches. Jumps over local
    /// times that can't match stop where the clock goes back, since the times it repeats may match again.
    /// </summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        var start = after.UtcDateTime;
        var utc = new DateTime(start.Ticks - (start.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc).AddMinutes(1);
        var end = utc.AddYears(SearchYears);
        while (utc < end)
        {
            var time = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), DateTimeKind.Unspecified);
            DateTime skipTo;
            if (!_months[time.Month])
            {
                skipTo = new DateTime(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
            }
            else if (!DayMatches(time))
            {
                skipTo = time.Date.AddDays(1);
            }
            else if (!_hours[time.Hour])
            {
                skipTo = time.Date.AddHours(time.Hour + 1);
            }
            else if (!_minutes[time.Minute])
            {
                utc = utc.AddMinutes(1);
                continue;
            }
            else
            {
                return new DateTimeOffset(utc, TimeSpan.Zero);
            }

            utc = FirstUtcAt(skipTo, zone, utc) is { } next ? UntilClockGoesBack(utc, next, zone) : utc.AddMinutes(1);
        }

        return null;
    }

    /// <summary>
    /// The first moment after <paramref name="utc"/> the clock in <paramref name="zone"/> shows <paramref name="local"/>
    /// (or the first local time after it that exists), or null when it doesn't come before the clock does.
    /// </summary>
    private static DateTime? FirstUtcAt(DateTime local, TimeZoneInfo zone, DateTime utc)
    {
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        // A repeated time has one offset per pass; the bigger offset is the earlier pass.
        TimeSpan[] offsets = zone.IsAmbiguousTime(local) ? [.. zone.GetAmbiguousTimeOffsets(local).OrderDescending()] : [zone.GetUtcOffset(local)];
        foreach (var offset in offsets)
        {
            var candidate = DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
            if (candidate > utc)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="to"/>, or the moment the clock goes back between <paramref name="from"/> and it: the local times
    /// it repeats may be before the one skipped from, and match. Assumes at most one change of offset in between, which
    /// holds for jumps of at most a month.
    /// </summary>
    private static DateTime UntilClockGoesBack(DateTime from, DateTime to, TimeZoneInfo zone)
    {
        var before = zone.GetUtcOffset(from);
        if (zone.GetUtcOffset(to) >= before)
        {
            return to;
        }

        // Find the first minute with the new offset.
        DateTime low = from, high = to;
        while (true)
        {
            var half = (high - low).Ticks / 2;
            half -= half % TimeSpan.TicksPerMinute;
            if (half == 0)
            {
                return high;
            }

            var middle = low.AddTicks(half);
            if (zone.GetUtcOffset(middle) == before)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }
    }

    private bool DayMatches(DateTime time)
    {
        bool day = _days[time.Day], weekday = _weekdays[(int)time.DayOfWeek];
        return _dayStartsWithStar || _weekdayStartsWithStar ? day && weekday : day || weekday;
    }

    private static bool Fill(string field, bool[] values, int min, int max, string[]? names)
    {
        foreach (var part in field.Split(','))
        {
            var slash = part.IndexOf('/', StringComparison.Ordinal);
            var range = slash < 0 ? part : part[..slash];
            var step = 1;
            if (slash >= 0 && (!int.TryParse(part[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1))
            {
                return false;
            }

            int from, to;
            if (range == "*")
            {
                (from, to) = (min, max);
            }
            else if (range.Split('-') is [var first, var last])
            {
                if (Value(first, min, max, names) is not { } a || Value(last, min, max, names) is not { } b || a > b)
                {
                    return false;
                }

                (from, to) = (a, b);
            }
            else if (Value(range, min, max, names) is { } single)
            {
                // "5/10" means every 10 from 5.
                (from, to) = (single, slash >= 0 ? max : single);
            }
            else
            {
                return false;
            }

            // A long counter, so a huge step (1/2147483647) ends the loop instead of overflowing.
            for (long value = from; value <= to; value += step)
            {
                values[value] = true;
            }
        }

        return true;
    }

    private static int? Value(string text, int min, int max, string[]? names)
    {
        if (names is not null && Array.FindIndex(names, n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index)
        {
            return index + (min == 1 ? 1 : 0);
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max ? value : null;
    }
}
