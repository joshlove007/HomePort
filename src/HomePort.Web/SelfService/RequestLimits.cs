namespace HomePort.Web.SelfService;

/// <summary>
/// Sliding-window counters for the self-service pages and the test email, kept in memory: at most N hits per key in a
/// window. Keys are like <c>recover-ip:10.0.0.5</c> or <c>recover-user:12</c>. Memory is bounded: past
/// <see cref="MaxKeys"/> keys, ones with no hit in the last hour go; if that isn't enough, new keys are refused
/// (counted as over the limit), never left uncounted.
/// </summary>
internal sealed class RequestLimits(TimeProvider time)
{
    public const int MaxKeys = 10_000;

    private static readonly TimeSpan LongestWindow = TimeSpan.FromHours(1);

    private readonly Dictionary<string, List<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Counts a hit for <paramref name="key"/> unless it already had <paramref name="limit"/> in <paramref name="window"/>; false then.</summary>
    public bool TryHit(string key, int limit, TimeSpan window)
    {
        lock (_lock)
        {
            if (IsLimitedLocked(key, limit, window, out var hits))
            {
                return false;
            }

            hits!.Add(time.GetUtcNow());
            return true;
        }
    }

    /// <summary>Whether <paramref name="key"/> had <paramref name="limit"/> hits in <paramref name="window"/>, without counting one.</summary>
    public bool IsLimited(string key, int limit, TimeSpan window)
    {
        lock (_lock)
        {
            return IsLimitedLocked(key, limit, window, out _);
        }
    }

    /// <summary>Counts a hit for <paramref name="key"/> whatever the limit (a failure counted after the fact).</summary>
    public void Hit(string key)
    {
        lock (_lock)
        {
            if (Find(key) is { } hits)
            {
                hits.Add(time.GetUtcNow());
            }
        }
    }

    private bool IsLimitedLocked(string key, int limit, TimeSpan window, out List<DateTimeOffset>? hits)
    {
        hits = Find(key);
        if (hits is null)
        {
            return true;
        }

        var now = time.GetUtcNow();
        hits.RemoveAll(hit => now - hit >= LongestWindow);
        return hits.Count(hit => now - hit < window) >= limit;
    }

    private List<DateTimeOffset>? Find(string key)
    {
        if (_hits.TryGetValue(key, out var hits))
        {
            return hits;
        }

        if (_hits.Count >= MaxKeys)
        {
            var now = time.GetUtcNow();
            foreach (var (stale, _) in _hits.Where(pair => pair.Value.TrueForAll(hit => now - hit >= LongestWindow)).ToList())
            {
                _hits.Remove(stale);
            }

            if (_hits.Count >= MaxKeys)
            {
                return null;
            }
        }

        hits = [];
        _hits[key] = hits;
        return hits;
    }
}
