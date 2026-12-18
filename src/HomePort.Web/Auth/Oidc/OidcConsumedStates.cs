namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// States of sign-ins whose callback already ran. The encrypted cookie holds the pending sign-in; this only remembers
/// which ones were used, so a replayed cookie with a fresh code is refused. An entry is needed only while its cookie
/// would still be accepted (<see cref="OidcPending.Lifetime"/> after it was made), the set is capped with the oldest
/// dropped first, and expired entries are swept at most once a minute. In memory: a restart forgets it, and a cookie
/// from before the restart can be used at most once more within its 10 minutes.
/// </summary>
internal sealed class OidcConsumedStates(TimeProvider time, int capacity = 10_000)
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

    /// <summary>True the first time for <paramref name="state"/>, false when it was already used.</summary>
    /// <param name="keepUntil">When the state's cookie stops being accepted anyway.</param>
    public bool TryConsume(string state, DateTimeOffset keepUntil)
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
                return false;
            }

            while (_consumed.Count >= capacity && _order.TryDequeue(out var oldest))
            {
                _consumed.Remove(oldest);
            }

            _consumed[state] = keepUntil;
            _order.Enqueue(state);
            return true;
        }
    }

    // Entries arrive roughly in expiry order, so expired ones collect at the front of the queue.
    private void Sweep(DateTimeOffset now)
    {
        while (_order.TryPeek(out var oldest) && _consumed[oldest] <= now)
        {
            _order.Dequeue();
            _consumed.Remove(oldest);
        }
    }
}
