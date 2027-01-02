using System.Globalization;
using HomePort.Web.Hosting;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// At most one alert per <see cref="SecurityAlert.ThrottleKey"/> (an event and its account or address) per
/// <see cref="Window"/>. The ones held back are counted, and once the window is over one summary alert says how many
/// there were, so a burst of failed sign-ins is two messages, not two hundred. Kept in memory and bounded; every window still
/// running is saved with the watcher's checkpoint, so a restart doesn't start the counting again.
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

    /// <summary>
    /// This many alerts of one key go out per window for their new <see cref="SecurityAlert.Kinds"/> and for what they made weaker, the
    /// first one included. After those, only the first of each kind of setting (<see cref="Settings.TokenFields.KindOf"/>) that
    /// made something weaker or changes who signs in. So nothing that came before keeps one of those from alerting.
    /// </summary>
    public const int OrdinaryPlaces = 7;

    // How many held-back accounts or addresses a summary names.
    private const int NamesKept = 20;

    private const int MaxKeys = 10_000;

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    // What decides who signs in and isn't as it was at the last alert about it, with the mark it had then. For all keys
    // together: one token can change what another alerted about. Marks are made anew at every start, so one from before it is
    // never the same again and only its next alert clears it.
    private readonly Dictionary<string, string> _sinceAlert = new(StringComparer.Ordinal);
    private DateTime _failuresStart = DateTime.MinValue;
    private int _failuresPassed;

    /// <summary>
    /// Whether <paramref name="alert"/> goes out now. When it doesn't, it's counted (and its accounts or addresses
    /// named) for its key's summary. Alerts to send first come back in <paramref name="extra"/>: a summary due from an
    /// earlier window of the same key, the prompt note that failed sign-ins went over <see cref="FailureCap"/>, or
    /// <paramref name="alert"/> itself with more to say, such as what waits for the summary from here on.
    /// Windows follow the alerts' own times, except those later than the clock (<paramref name="now"/>): one that opened
    /// while the clock ran ahead holds nothing back.
    /// </summary>
    public bool TryPass(SecurityAlert alert, DateTime now, out IReadOnlyList<SecurityAlert> extra)
    {
        extra = [];
        var at = ClockAhead.IsAhead(alert.Time, now) ? now : alert.Time;
        lock (_lock)
        {
            var othersSignIn = NoteWhoSignsIn(alert);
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
                if (!slot!.PassNews(alert, othersSignIn, out var spent))
                {
                    slot.Hold(alert, othersSignIn);
                    return false;
                }

                var full = NameWhoSignsIn(alert);
                var minutes = ((int)Window.TotalMinutes).ToString(CultureInfo.InvariantCulture);
                if (slot.Passed == OrdinaryPlaces)
                {
                    full = full with { Text = full.Text + " More ordinary changes like these wait for one summary now. Of those that may make something weaker or change who signs in, " +
                        "the first about each kind of setting still comes at once." };
                }
                else if (spent.Count > 0)
                {
                    full = full with { Text = full.Text + $" That's the last about {string.Join(" and ", spent)} that HomePort sends at once for now: more until {minutes} minutes after the first " +
                        "wait for one summary, also when they make something weaker; it names those first. Don't wait for it: check what's making these changes now." };
                }

                extra = full == alert ? [] : [full];
                return extra.Count == 0;
            }

            var first = NameWhoSignsIn(alert);
            if (slot is not null && Summary(slot, at) is { } ended)
            {
                extra = [ended];
            }
            else if (_slots.Count >= MaxKeys)
            {
                _slots.Remove(_slots.MinBy(pair => pair.Value.Start).Key);
            }

            _slots[alert.ThrottleKey] = new Slot(first, at);
            if (first == alert)
            {
                return true;
            }

            extra = [.. extra, first];
            return false;
        }
    }

    /// <summary>Notes what it changed of that. Returns what sign-in uses after it that isn't as it was at the last alert.</summary>
    private List<string> NoteWhoSignsIn(SecurityAlert alert)
    {
        foreach (var field in alert.WhoSignsIn)
        {
            if (_sinceAlert.TryAdd(field.Name, field.Was ?? string.Empty) || _sinceAlert[field.Name] != field.Now)
            {
                continue;
            }

            _sinceAlert.Remove(field.Name);
        }

        return [.. _sinceAlert.Keys.Where(name => alert.InUse.Contains(Settings.TokenFields.PartOf(name), StringComparer.Ordinal))];
    }

    /// <summary>
    /// For one that goes out: names whatever else isn't as it was at the last alert, of the parts it's about and those sign-in
    /// uses. From here on they're compared with how they are now.
    /// </summary>
    private SecurityAlert NameWhoSignsIn(SecurityAlert alert)
    {
        var parts = alert.InUse.Concat(alert.WhoSignsIn.Select(field => Settings.TokenFields.PartOf(field.Name))).ToHashSet(StringComparer.Ordinal);
        List<string> names = [.. _sinceAlert.Keys.Where(name => parts.Contains(Settings.TokenFields.PartOf(name)))];
        foreach (var name in names)
        {
            _sinceAlert.Remove(name);
        }

        List<string> others = [.. names.Except(alert.Subjects, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return others.Count == 0 ? alert : alert with
        {
            Text = alert.Text + $" Also changed since the last alert about who signs in: {string.Join(", ", others)}.",
            Subjects = [.. alert.Subjects, .. others],
        };
    }

    /// <summary>Every window still running with its counters, for the watcher's checkpoint: also one that held nothing back yet.</summary>
    public ThrottleState Checkpoint()
    {
        lock (_lock)
        {
            return new ThrottleState([.. _slots.Values.OrderBy(slot => slot.Start).Select(slot => slot.Save())], new(_sinceAlert, StringComparer.Ordinal), _failuresStart, _failuresPassed);
        }
    }

    /// <summary>After a start: the windows go on, and a summary comes at its time, or with the next <see cref="Due"/> when that's past.</summary>
    public void Restore(ThrottleState? saved)
    {
        lock (_lock)
        {
            if (saved is not null && saved.FailuresStart > _failuresStart)
            {
                (_failuresStart, _failuresPassed) = (saved.FailuresStart, saved.FailuresPassed);
            }

            foreach (var slot in saved?.Windows ?? [])
            {
                _slots.TryAdd(slot.First.ThrottleKey, new Slot(slot));
            }

            foreach (var (name, mark) in saved?.SinceAlert ?? [])
            {
                _sinceAlert.TryAdd(name, mark);
            }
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
            many.Hold(alert, []);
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
        // All of them, however many: a token can only name HomePort's own fields.
        var weaker = slot.Weaker.Count == 0 ? string.Empty
            : $" These got or may have got weaker: {string.Join(", ", slot.Weaker.Select(field => field.Value is { } level ? $"{field.Key} ({Settings.WeakerField.LevelWords(level)})" : field.Key))}.";
        var named = weaker + (slot.Names.Count == 0 ? string.Empty
            : weaker.Length > 0 ? $" Others were about {string.Join(", ", slot.Names)}{(slot.OtherNames > 0 ? $" and {slot.OtherNames.ToString(CultureInfo.InvariantCulture)} more" : string.Empty)}."
            : $" They were about {string.Join(", ", slot.Names)}{(slot.OtherNames > 0 ? $" and {slot.OtherNames.ToString(CultureInfo.InvariantCulture)} more" : string.Empty)}.");
        var who = slot.Who.Count == 0 ? string.Empty
            : $" Who and where from: {string.Join(", ", slot.Who)}{(slot.OtherWho > 0 ? $" and {slot.OtherWho.ToString(CultureInfo.InvariantCulture)} more" : string.Empty)}.";
        return first with
        {
            Id = Guid.NewGuid(),
            Title = $"{count} more: {first.Title}",
            Text = $"{count} more alert(s) like \"{first.Title}\"{(first.How is null ? string.Empty : $", {first.How},")} were held back in the {minutes} minutes after it.{named}{who} The audit log has each one.",
            Time = now,
            Count = slot.HeldBack,
            Subjects = [.. slot.Weaker.Keys, .. slot.Names],
        };
    }

    private sealed class Slot(SecurityAlert first, DateTime start)
    {
        // Without the marks: the ones made after a start are all new.
        public Slot(AlertWindow saved)
            : this(saved.First, saved.Start)
        {
            (Passed, HeldBack, OtherNames, OtherWho) = (saved.Passed, saved.HeldBack, saved.OtherNames, saved.OtherWho);
            _kinds.UnionWith(saved.Kinds);
            _spent.UnionWith(saved.Spent);
            Names.AddRange(saved.Names);
            Who.AddRange(saved.Who);
            foreach (var (name, level) in saved.Levels)
            {
                _levels[name] = level;
            }

            foreach (var (name, level) in saved.Weaker)
            {
                Weaker[name] = level;
            }
        }

        public AlertWindow Save() => new(First, Start, Passed, HeldBack, [.. _kinds], [.. _spent], new(_levels), new(Weaker), [.. Names], OtherNames, [.. Who], OtherWho);

        public SecurityAlert First { get; } = first;

        public DateTime Start { get; } = start;

        /// <summary>How many went out in this window, the first included.</summary>
        public int Passed { get; private set; } = 1;

        public int HeldBack { get; private set; }

        private readonly HashSet<string> _kinds = new(first.Kinds, StringComparer.Ordinal);

        // The kinds of setting whose place after the ordinary ones is taken.
        private readonly HashSet<string> _spent = new(StringComparer.Ordinal);

        // What alerted last of each field: how far a number went, and the marks of anything else, with what it
        // was before. So back and forth is nothing new.
        private readonly Dictionary<string, long> _levels = first.Numbers.ToDictionary(field => field.Name, field => field.Level!.Value, StringComparer.Ordinal);
        private readonly HashSet<(string, string?)> _marks = [.. first.Weakened.Where(field => field.Level is null).SelectMany(Marks)];

        /// <summary>The fields that got weaker and were held back, and how far the weakest of a number went.</summary>
        public Dictionary<string, long?> Weaker { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether it's about a kind of change none of those that went out had, made something weaker than they said, or left others
        /// deciding who signs in (<paramref name="othersSignIn"/>), and there's room for it: <see cref="OrdinaryPlaces"/>, and then one
        /// place for each kind of setting, which come back in <paramref name="spent"/> when this took them.
        /// </summary>
        public bool PassNews(SecurityAlert alert, IEnumerable<string> othersSignIn, out List<string> spent)
        {
            spent = [];
            List<string> weaker = [.. alert.Weakened.Where(IsNews).Select(field => field.Name).Concat(othersSignIn).Select(Settings.TokenFields.KindOf).Distinct(StringComparer.Ordinal)];
            if (Passed < OrdinaryPlaces)
            {
                if (weaker.Count == 0 && alert.Kinds.All(_kinds.Contains))
                {
                    return false;
                }
            }
            else
            {
                spent = [.. weaker.Where(_spent.Add)];
                if (spent.Count == 0)
                {
                    return false;
                }
            }

            // This is the last people heard of these, so what counts is how they are now: getting weaker from here is news again.
            _kinds.UnionWith(alert.Kinds);
            foreach (var field in alert.Numbers)
            {
                _levels[field.Name] = field.Level!.Value;
            }

            _marks.RemoveWhere(mark => alert.Kinds.Contains(mark.Item1, StringComparer.Ordinal) && !alert.Weakened.Any(field => field.Name == mark.Item1));
            _marks.UnionWith(alert.Weakened.Where(field => field.Level is null).SelectMany(Marks));
            Passed++;
            return true;
        }

        private bool IsNews(Settings.WeakerField field) =>
            field.Level is { } level ? !_levels.TryGetValue(field.Name, out var last) || level > last : !_marks.Contains((field.Name, field.Now));

        private static IEnumerable<(string, string?)> Marks(Settings.WeakerField field) => [(field.Name, field.Now), (field.Name, field.Was)];

        /// <summary>The accounts or addresses held back, at most <see cref="NamesKept"/> of them; <see cref="OtherNames"/> counts the rest.</summary>
        public List<string> Names { get; } = [];

        public int OtherNames { get; private set; }

        /// <summary>Who did those, and the addresses they came from, at most <see cref="NamesKept"/>; <see cref="OtherWho"/> counts the rest.</summary>
        public List<string> Who { get; } = [];

        public int OtherWho { get; private set; }

        /// <summary>Counts it, and keeps what it would have named for the summary.</summary>
        /// <param name="othersSignIn">What somebody else may have changed and decides who signs in since this one: news too, until it alerts.</param>
        public void Hold(SecurityAlert alert, IEnumerable<string> othersSignIn)
        {
            HeldBack++;
            foreach (var name in othersSignIn)
            {
                Weaker.TryAdd(name, null);
                Names.Remove(name);
            }

            foreach (var field in alert.Weakened)
            {
                Weaker[field.Name] = Weaker.GetValueOrDefault(field.Name) is { } worst && field.Level is { } level ? Math.Max(worst, level) : field.Level;
                Names.Remove(field.Name);
            }

            foreach (var name in alert.Subjects.Where(name => !Weaker.ContainsKey(name) && !Names.Contains(name, StringComparer.Ordinal) && (alert.NameAgain || !First.Subjects.Contains(name, StringComparer.Ordinal))))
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

            // Failed sign-ins over the cap are about accounts and addresses already.
            if (First.ThrottleKey == ManyFailuresKey)
            {
                return;
            }

            foreach (var who in new[] { alert.By ?? (alert.Account is null ? null : AuditAlerts.Name(alert.Account)), alert.Address }.OfType<string>().Where(who => who.Length > 0 && !Names.Contains(who, StringComparer.Ordinal) && !Who.Contains(who, StringComparer.Ordinal)))
            {
                if (Who.Count < NamesKept)
                {
                    Who.Add(who);
                }
                else
                {
                    OtherWho++;
                }
            }
        }
    }
}

/// <summary>What <see cref="SecurityAlertThrottle"/> keeps over a restart. Names, numbers and marks, never a setting's value.</summary>
internal sealed record ThrottleState(List<AlertWindow> Windows, Dictionary<string, string> SinceAlert, DateTime FailuresStart, int FailuresPassed);

/// <summary>A window still running (<see cref="SecurityAlertThrottle.Window"/>): what went out in it and what waits for its summary.</summary>
internal sealed record AlertWindow(
    SecurityAlert First, DateTime Start, int Passed, int HeldBack, List<string> Kinds, List<string> Spent, Dictionary<string, long> Levels, Dictionary<string, long?> Weaker, List<string> Names, int OtherNames, List<string> Who, int OtherWho);
