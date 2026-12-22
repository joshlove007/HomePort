namespace HomePort.Web.Homepage.Widgets.Ship;

/// <summary>
/// How many of something SHIP counted since local midnight, worked out from its running totals.
/// <paramref name="Since"/> is null when the count covers the whole day; otherwise when HomePort started counting (it
/// only sees SHIP's totals while the card is being looked at). <paramref name="Restarted"/>: a total went down, so SHIP
/// restarted in between and what it counted just before that is missing.
/// </summary>
internal sealed record ShipCount(long Count, DateTimeOffset? Since, bool Restarted);

/// <summary>
/// Today's sign-ins and password resets from SHIP's counters, which only ever go up until SHIP restarts. Each reading
/// adds what the counter grew by since the reading before; a counter that went down means SHIP restarted, so its new
/// value is all it counted since then. The count is never negative. A day starts from the last reading of the day
/// before (as good as midnight when it was taken shortly before midnight), or from the first reading of the day.
/// One per install (a singleton), for one SHIP address and token at a time; another address starts over.
/// </summary>
internal sealed class ShipDailyCounts
{
    /// <summary>A last reading this close to midnight counts as taken at midnight.</summary>
    public static readonly TimeSpan MidnightGrace = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private string? _key;
    private Counter? _signIns;
    private Counter? _resets;

    /// <summary>Adds a reading taken at <paramref name="now"/> and returns today's counts; null for a counter SHIP didn't send.</summary>
    public (ShipCount? SignIns, ShipCount? Resets) Observe(string key, double? signIns, double? resets, DateTimeOffset now, TimeZoneInfo zone)
    {
        lock (_lock)
        {
            if (_key != key)
            {
                (_key, _signIns, _resets) = (key, null, null);
            }

            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            _signIns = Next(_signIns, signIns, now, today, zone);
            _resets = Next(_resets, resets, now, today, zone);
            return (signIns is null ? null : _signIns?.Count, resets is null ? null : _resets?.Count);
        }
    }

    private static Counter? Next(Counter? counter, double? value, DateTimeOffset now, DateOnly today, TimeZoneInfo zone)
    {
        if (value is not { } total)
        {
            return counter;
        }

        if (counter is null)
        {
            return Counter.Start(today, total, now);
        }

        if (counter.Day != today)
        {
            var last = TimeZoneInfo.ConvertTime(counter.LastAt, zone);
            if (DateOnly.FromDateTime(last.DateTime) != today.AddDays(-1))
            {
                return Counter.Start(today, total, now);
            }

            var midnight = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(today.ToDateTime(TimeOnly.MinValue)));
            counter = counter with { Day = today, Total = 0, Restarted = false, Since = midnight - last <= MidnightGrace ? null : counter.LastAt };
        }

        return total >= counter.Last
            ? counter with { Total = counter.Total + (long)(total - counter.Last), Last = total, LastAt = now }
            : counter with { Total = counter.Total + (long)total, Last = total, LastAt = now, Restarted = true };
    }

    private sealed record Counter(DateOnly Day, long Total, double Last, DateTimeOffset LastAt, DateTimeOffset? Since, bool Restarted)
    {
        public static Counter Start(DateOnly day, double total, DateTimeOffset now) => new(day, 0, total, now, now, false);

        public ShipCount Count => new(Total, Since, Restarted);
    }
}
