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

    /// <summary>The first time strictly after <paramref name="after"/> the expression matches in <paramref name="zone"/>, or null if none within a few years.</summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var time = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);
        var end = time.AddYears(SearchYears);
        while (time < end)
        {
            if (!_months[time.Month])
            {
                time = new DateTime(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
            }
            else if (!DayMatches(time))
            {
                time = time.Date.AddDays(1);
            }
            else if (!_hours[time.Hour])
            {
                time = time.Date.AddHours(time.Hour + 1);
            }
            else if (!_minutes[time.Minute] || zone.IsInvalidTime(time))
            {
                time = time.AddMinutes(1);
            }
            else
            {
                var utc = TimeZoneInfo.ConvertTimeToUtc(time, zone);
                // When clocks go back an hour, the same local time comes round again: run it once.
                if (utc > after.UtcDateTime)
                {
                    return new DateTimeOffset(utc, TimeSpan.Zero);
                }

                time = time.AddMinutes(1);
            }
        }

        return null;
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
