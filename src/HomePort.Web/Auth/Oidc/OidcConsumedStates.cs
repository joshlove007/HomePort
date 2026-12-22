namespace HomePort.Web.Auth.Oidc;

/// <summary>What happened when a callback tried to use its state.</summary>
internal enum StateUse
{
    /// <summary>First use: go on.</summary>
    Consumed,

    /// <summary>The state was used before: a replay.</summary>
    AlreadyUsed,

    /// <summary>Too many states are still remembered to take another without forgetting one; refuse for now.</summary>
    Full,
}

/// <summary>
/// States of sign-ins whose callback already ran. The encrypted cookie holds the pending sign-in; this only remembers
/// which ones were used, so a replayed cookie with a fresh code is refused. An entry is needed only while its cookie
/// would still be accepted (<see cref="OidcPending.Lifetime"/> after it was made) and is never dropped before then:
/// when the set is full, new callbacks are refused until entries expire (failing closed rather than forgetting a used
/// state). Expired entries, in whatever order they expire, are swept at most once a minute and whenever the set is full. In memory: a restart forgets
/// it, and a cookie from before the restart can be used at most once more within its 10 minutes.
/// </summary>
internal sealed class OidcConsumedStates(TimeProvider time, int capacity = 100_000)
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _consumed = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private DateTimeOffset _nextSweep;

    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _consumed.Count;
            }
        }
    }

    /// <summary>Whether <paramref name="state"/> is remembered and hasn't expired.</summary>
    public bool Contains(string state)
    {
        lock (_lock)
        {
            return _consumed.TryGetValue(state, out var keepUntil) && keepUntil > time.GetUtcNow();
        }
    }

    /// <param name="keepUntil">When the state's cookie stops being accepted anyway.</param>
    public StateUse TryConsume(string state, DateTimeOffset keepUntil)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (now >= _nextSweep)
            {
                Sweep(now);
                _nextSweep = now + SweepEvery;
            }

            if (_consumed.ContainsKey(state))
            {
                return StateUse.AlreadyUsed;
            }

            if (_consumed.Count >= capacity)
            {
                Sweep(now);
                if (_consumed.Count >= capacity)
                {
                    return StateUse.Full;
                }
            }

            _consumed[state] = keepUntil;
            _order.Enqueue(state);
            return StateUse.Consumed;
        }
    }

    /// <summary>
    /// Forgets <paramref name="state"/> again, for a use that failed before anything was saved: the same state may then
    /// be used once more.
    /// </summary>
    public void Forget(string state)
    {
        lock (_lock)
        {
            if (!_consumed.Remove(state))
            {
                return;
            }

            // Out of the queue too, so using it again queues it once. Only after a failure, so a full pass is fine.
            var kept = _order.Where(queued => queued != state).ToList();
            _order.Clear();
            kept.ForEach(_order.Enqueue);
        }
    }

    // Entries can expire out of order (each keeps its own cookie's deadline), so look at all of them. Only expired
    // ones go. This runs at most once a minute, or when the set is full, so the full pass is cheap enough.
    private void Sweep(DateTimeOffset now)
    {
        var count = _order.Count;
        for (var i = 0; i < count; i++)
        {
            var state = _order.Dequeue();
            if (_consumed[state] <= now)
            {
                _consumed.Remove(state);
            }
            else
            {
                _order.Enqueue(state);
            }
        }
    }
}
