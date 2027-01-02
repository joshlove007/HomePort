using System.Globalization;
using HomePort.Web.Hosting;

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

    /// <summary>
    /// At most this many failed sign-in and lockout alerts go out per window, whatever their accounts or addresses;
    /// those about Admins and Co-Admins (<see cref="SecurityAlert.Privileged"/>) don't count and are never held for it.
    /// </summary>
    public const int FailureCap = 5;

    // How many held-back accounts or addresses a summary names.
    private const int NamesKept = 20;

    private const int MaxKeys = 10_000;

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private DateTime _failuresStart = DateTime.MinValue;
    private int _failuresPassed;

    /// <summary>
    /// Whether <paramref name="alert"/> goes out now. When it doesn't, it's counted (and its accounts or addresses
    /// named) for its key's summary. Alerts to send first come back in <paramref name="extra"/>: a summary due from an
    /// earlier window of the same key, or the prompt note that failed sign-ins went over <see cref="FailureCap"/>.
    /// Windows follow the alerts' own times, except those later than the clock (<paramref name="now"/>): one that opened
    /// while the clock ran ahead holds nothing back.
    /// </summary>
    public bool TryPass(SecurityAlert alert, DateTime now, out IReadOnlyList<SecurityAlert> extra)
    {
        extra = [];
        var at = ClockAhead.IsAhead(alert.Time, now) ? now : alert.Time;
        lock (_lock)
        {
            var open = _slots.TryGetValue(alert.ThrottleKey, out var slot) && IsOpen(slot.Start, at, now);
            if (!open && alert.Event == SecurityEvent.FailedSignIns && alert.ThrottleKey != ManyFailuresKey && !alert.Privileged)
            {
                if (!IsOpen(_failuresStart, at, now))
                {
                    _failuresStart = at;
                    _failuresPassed = 0;
                }

                if (_failuresPassed >= FailureCap)
                {
                    extra = HoldAsMany(alert, at, now);
                    return false;
                }

                _failuresPassed++;
            }

            if (open)
            {
                slot!.Hold(alert);
                return false;
            }

            if (slot is not null && Summary(slot, at) is { } ended)
            {
                extra = [ended];
            }
            else if (_slots.Count >= MaxKeys)
            {
                _slots.Remove(_slots.MinBy(pair => pair.Value.Start).Key);
            }

            _slots[alert.ThrottleKey] = new Slot(alert, at);
            return true;
        }
    }

    private static bool IsOpen(DateTime start, DateTime at, DateTime now) => at - start < Window && !ClockAhead.IsAhead(start, now);

    // Over the cap: the first one in a window goes out at once as a note naming it (it opens the "many" key), later
    // ones are counted and named under that key for its summary. Returns what to send now, the previous window's
    // summary of the key first when it ended without one going out yet.
    private List<SecurityAlert> HoldAsMany(SecurityAlert alert, DateTime at, DateTime now)
    {
        if (_slots.TryGetValue(ManyFailuresKey, out var many) && IsOpen(many.Start, at, now))
        {
            many.Hold(alert);
            return [];
        }

        var send = new List<SecurityAlert>();
        if (many is not null && Summary(many, at) is { } ended)
        {
            send.Add(ended);
        }

        var who = alert.Subjects.Count > 0 ? string.Join(", ", alert.Subjects) : "another account or address";
        var note = new SecurityAlert(SecurityEvent.FailedSignIns, "Failed sign-ins for more accounts or addresses",
            $"Failed sign-ins went over the limit for more accounts or addresses than HomePort alerts on one by one, starting with {who}. " +
            $"Any more in the next {((int)Window.TotalMinutes).ToString(CultureInfo.InvariantCulture)} minutes follow in one summary that names them.",
            at, ManyFailuresKey, alert.Account, alert.Address) { Subjects = alert.Subjects };
        _slots[ManyFailuresKey] = new Slot(note, at);
        send.Add(note);
        return send;
    }

    /// <summary>
    /// Ends the windows that are over by <paramref name="by"/> (behind the clock, <paramref name="now"/>, while catching up)
    /// and those from a clock that ran ahead. Returns a summary for each that held alerts back.
    /// </summary>
    public List<SecurityAlert> Due(DateTime by, DateTime now)
    {
        var due = new List<SecurityAlert>();
        lock (_lock)
        {
            foreach (var (key, slot) in _slots.Where(pair => !IsOpen(pair.Value.Start, by, now)).ToList())
            {
                _slots.Remove(key);
                if (Summary(slot, by) is { } summary)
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
        var named = slot.Names.Count == 0 ? string.Empty
            : $" They were about {string.Join(", ", slot.Names)}{(slot.OtherNames > 0 ? $" and {slot.OtherNames.ToString(CultureInfo.InvariantCulture)} more" : string.Empty)}.";
        return first with
        {
            Id = Guid.NewGuid(),
            Title = $"{count} more: {first.Title}",
            Text = $"{count} more alert(s) like \"{first.Title}\"{(first.How is null ? string.Empty : $", {first.How},")} were held back in the {minutes} minutes after it.{named} The audit log has each one.",
            Time = now,
            Count = slot.HeldBack,
            Subjects = slot.Names,
        };
    }

    private sealed class Slot(SecurityAlert first, DateTime start)
    {
        public SecurityAlert First { get; } = first;

        public DateTime Start { get; } = start;

        public int HeldBack { get; private set; }

        /// <summary>The accounts or addresses held back, at most <see cref="NamesKept"/> of them; <see cref="OtherNames"/> counts the rest.</summary>
        public List<string> Names { get; } = [];

        public int OtherNames { get; private set; }

        public void Hold(SecurityAlert alert)
        {
            HeldBack++;
            foreach (var name in alert.Subjects.Where(name => !Names.Contains(name, StringComparer.Ordinal) && (alert.NameAgain || !First.Subjects.Contains(name, StringComparer.Ordinal))))
            {
                if (Names.Count < NamesKept)
                {
                    Names.Add(name);
                }
                else
                {
                    OtherNames++;
                }
            }
        }
    }
}
