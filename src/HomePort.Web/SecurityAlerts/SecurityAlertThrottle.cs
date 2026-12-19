using System.Globalization;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// At most one alert per <see cref="SecurityAlert.ThrottleKey"/> (an event and its account or address) per
/// <see cref="Window"/>. The ones held back are counted, and once the window is over one summary alert says how many
/// there were, so a burst of failed sign-ins is two messages, not two hundred. Kept in memory and bounded.
/// </summary>
internal sealed class SecurityAlertThrottle
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>Where failed sign-in alerts over <see cref="FailureCap"/> (and the aggregated ones) are counted.</summary>
    public const string ManyFailuresKey = "failed-signins:many";

    /// <summary>At most this many failed sign-in and lockout alerts go out per window, whatever their accounts or addresses.</summary>
    public const int FailureCap = 5;

    private const int MaxKeys = 10_000;

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private DateTime _failuresStart = DateTime.MinValue;
    private int _failuresPassed;

    /// <summary>
    /// Whether <paramref name="alert"/> goes out now. When it doesn't, it's counted for its key's summary. A summary due
    /// from an earlier window of the same key comes back in <paramref name="summary"/>, to send first.
    /// </summary>
    public bool TryPass(SecurityAlert alert, out SecurityAlert? summary)
    {
        summary = null;
        lock (_lock)
        {
            var open = _slots.TryGetValue(alert.ThrottleKey, out var slot) && alert.Time - slot.Start < Window;
            if (!open && alert.Event == SecurityEvent.FailedSignIns && alert.ThrottleKey != ManyFailuresKey)
            {
                if (alert.Time - _failuresStart >= Window)
                {
                    _failuresStart = alert.Time;
                    _failuresPassed = 0;
                }

                if (_failuresPassed >= FailureCap)
                {
                    summary = HoldAsMany(alert);
                    return false;
                }

                _failuresPassed++;
            }

            if (open)
            {
                slot!.HeldBack++;
                return false;
            }

            if (slot is not null)
            {
                summary = Summary(slot, alert.Time);
            }
            else if (_slots.Count >= MaxKeys)
            {
                _slots.Remove(_slots.MinBy(pair => pair.Value.Start).Key);
            }

            _slots[alert.ThrottleKey] = new Slot(alert);
            return true;
        }
    }

    // Counted under one key, so the window's summary says how many more accounts or addresses were failing. Returns the
    // summary of that key's previous window when it ended without one going out yet.
    private SecurityAlert? HoldAsMany(SecurityAlert alert)
    {
        SecurityAlert? ended = null;
        if (!_slots.TryGetValue(ManyFailuresKey, out var many) || alert.Time - many.Start >= Window)
        {
            ended = many is null ? null : Summary(many, alert.Time);
            many = new Slot(new SecurityAlert(SecurityEvent.FailedSignIns, "Failed sign-ins for more accounts or addresses",
                "More accounts or addresses went over the failed sign-in limit.", alert.Time, ManyFailuresKey));
            _slots[ManyFailuresKey] = many;
        }

        many.HeldBack++;
        return ended;
    }

    /// <summary>Ends the windows that are over by <paramref name="now"/> and returns a summary for each that held alerts back.</summary>
    public List<SecurityAlert> Due(DateTime now)
    {
        var due = new List<SecurityAlert>();
        lock (_lock)
        {
            foreach (var (key, slot) in _slots.Where(pair => now - pair.Value.Start >= Window).ToList())
            {
                _slots.Remove(key);
                if (Summary(slot, now) is { } summary)
                {
                    due.Add(summary);
                }
            }
        }

        return due;
    }

    private static SecurityAlert? Summary(Slot slot, DateTime now)
    {
        if (slot.HeldBack == 0)
        {
            return null;
        }

        var first = slot.First;
        var count = slot.HeldBack.ToString(CultureInfo.InvariantCulture);
        var minutes = ((int)Window.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        return first with
        {
            Id = Guid.NewGuid(),
            Title = $"{count} more: {first.Title}",
            Text = $"{count} more alert(s) like \"{first.Title}\" were held back in the {minutes} minutes after it. The audit log has each one.",
            Time = now,
            Count = slot.HeldBack,
        };
    }

    private sealed class Slot(SecurityAlert first)
    {
        public SecurityAlert First { get; } = first;

        public DateTime Start { get; } = first.Time;

        public int HeldBack { get; set; }
    }
}
