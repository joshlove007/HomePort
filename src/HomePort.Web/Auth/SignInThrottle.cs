namespace HomePort.Web.Auth;

/// <summary>
/// Server-side sign-in rate limit (docs/spec/auth-and-sso.md §2.7, §9.4), kept in memory. Failures are counted per
/// account and per client IP over a sliding window; at <see cref="SigninSettings.MaxLoginAttempts"/> failures for an
/// account (or three times that for an IP, which may be a whole household) further attempts are refused for
/// <see cref="SigninSettings.LockoutMs"/>. The lockout is tracked on its own, so it lasts its full length even when
/// that is longer than the counting window.
/// </summary>
/// <remarks>
/// Callers pass an account key: <c>id:&lt;user id&gt;</c> for a known account (so typing the user name or the email
/// counts against the same limit), otherwise <c>name:&lt;normalised name&gt;</c>. Memory is bounded: at most
/// <c>maxTracked</c> keys, the least recently failed unlocked key making room for a new one; running lockouts are
/// never evicted, and stale keys are swept at most once a minute.
/// </remarks>
internal sealed class SignInThrottle(TimeProvider time, int maxTracked = 10_000)
{
    /// <summary>One shared key for input too long to be a real user name or password.</summary>
    public const string InvalidInputKey = "invalid";

    private const int IpMultiplier = 3;
    private const int EvictionSearch = 64;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // Keys from least to most recently failed, so eviction takes from the front without scanning everything.
    private readonly LinkedList<string> _order = new();
    private readonly Lock _lock = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public static string AccountKey(int userId) => "id:" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string AccountKey(string typedName) => "name:" + PasswordSignIn.NormalizeUsername(typedName);

    public bool IsLockedOut(string? ip, string account)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return IsLocked(account, now) || IsLocked(IpKey(ip), now);
        }
    }

    /// <summary>Counts a failure. Returns true when the account or the IP is now locked out.</summary>
    public bool RecordFailure(string? ip, string account, SigninSettings settings)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (now - _lastPrune >= PruneInterval)
            {
                Prune(now);
            }

            Add(account, settings.MaxAttempts, settings.LockoutLength, now);
            Add(IpKey(ip), settings.MaxAttempts * IpMultiplier, settings.LockoutLength, now);
            return IsLocked(account, now) || IsLocked(IpKey(ip), now);
        }
    }

    /// <summary>A successful sign-in clears the accounts' failures (not the IP's).</summary>
    public void RecordSuccess(params string[] accounts)
    {
        lock (_lock)
        {
            foreach (var account in accounts)
            {
                Remove(account);
            }
        }
    }

    /// <summary>Drops keys with no recent failures and no running lockout.</summary>
    internal void Prune(DateTimeOffset now)
    {
        lock (_lock)
        {
            _lastPrune = now;
            foreach (var (key, entry) in _entries.ToList())
            {
                entry.Failures.RemoveAll(t => now - t > Window);
                if (entry.Failures.Count == 0 && entry.LockedUntil <= now)
                {
                    Remove(key);
                }
            }
        }
    }

    internal int TrackedCount
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    private bool IsLocked(string? key, DateTimeOffset now) =>
        key is not null && _entries.TryGetValue(key, out var entry) && entry.LockedUntil > now;

    private void Add(string? key, int limit, TimeSpan lockout, DateTimeOffset now)
    {
        if (key is null)
        {
            return;
        }

        if (_entries.TryGetValue(key, out var entry))
        {
            _order.Remove(entry.Node);
            _order.AddLast(entry.Node);
        }
        else
        {
            if (_entries.Count >= maxTracked && !EvictOne(now))
            {
                // Everything tracked is a running lockout; those matter more than counting one more name.
                return;
            }

            entry = new Entry(_order.AddLast(key));
            _entries[key] = entry;
        }

        entry.Failures.RemoveAll(t => now - t > Window);
        entry.Failures.Add(now);
        // Only whether the limit is reached matters, so older failures beyond it needn't be kept.
        if (entry.Failures.Count > limit)
        {
            entry.Failures.RemoveRange(0, entry.Failures.Count - limit);
        }

        if (entry.Failures.Count >= limit && lockout > TimeSpan.Zero)
        {
            entry.LockedUntil = now + lockout;
        }
    }

    // Removes the least recently failed key that isn't locked out, looking at a bounded number of keys. Locked keys
    // it passes move to the back, so the next search starts with other keys.
    private bool EvictOne(DateTimeOffset now)
    {
        for (var looked = 0; looked < EvictionSearch && _order.First is { } node; looked++)
        {
            if (_entries[node.Value].LockedUntil <= now)
            {
                Remove(node.Value);
                return true;
            }

            _order.Remove(node);
            _order.AddLast(node);
        }

        return false;
    }

    private void Remove(string key)
    {
        if (_entries.Remove(key, out var entry))
        {
            _order.Remove(entry.Node);
        }
    }

    private static string? IpKey(string? ip) => string.IsNullOrEmpty(ip) ? null : "ip:" + ip;

    private sealed class Entry(LinkedListNode<string> node)
    {
        public LinkedListNode<string> Node { get; } = node;

        public List<DateTimeOffset> Failures { get; } = [];

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
