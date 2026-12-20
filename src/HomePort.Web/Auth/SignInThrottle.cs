namespace HomePort.Web.Auth;

/// <summary>Which throttle key a failed sign-in locked (<see cref="SignInThrottle.RecordFailure(string?, string, SigninSettings, out SignInLock)"/>).</summary>
[Flags]
internal enum SignInLock
{
    None = 0,
    Account = 1,
    Address = 2,

    /// <summary>The failure couldn't be counted (the table is full of running lockouts), so the attempt is refused.</summary>
    Untracked = 4,
}

/// <summary>
/// Server-side sign-in rate limit (docs/spec/auth-and-sso.md §2.7, §9.4), kept in memory. Failures are counted per
/// account and per client IP over a sliding window; at <see cref="SigninSettings.MaxLoginAttempts"/> failures for an
/// account (or three times that for an IP, which may be a whole household) further attempts are refused for
/// <see cref="SigninSettings.LockoutMs"/>. The lockout is tracked on its own, so it lasts its full length even when
/// that is longer than the counting window.
/// </summary>
/// <remarks>
/// <para>
/// Callers pass an account key: <c>id:&lt;user id&gt;</c> for a known account (so typing the user name or the email
/// counts against the same limit), otherwise <c>name:&lt;normalised name&gt;</c>.
/// </para>
/// <para>
/// Memory is bounded. Known accounts (<c>id:</c>) are always tracked and never evicted; there are only as many as
/// there are users. Everything else (typed names, IPs, oversized input) is capped at <c>maxTracked</c> keys: the least
/// recently failed one that isn't locked out makes room for a new one. When every candidate is a running lockout, the
/// attempt is refused rather than left uncounted. Stale keys are swept at most once a minute.
/// </para>
/// </remarks>
internal sealed class SignInThrottle(TimeProvider time, int maxTracked = 10_000)
{
    /// <summary>One shared key for input too long to be a real user name or password.</summary>
    public const string InvalidInputKey = "invalid";

    private const string AccountPrefix = "id:";
    private const int IpMultiplier = 3;
    private const int EvictionSearch = 64;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // Evictable keys from least to most recently failed, so eviction takes from the front without scanning everything.
    private readonly LinkedList<string> _order = new();
    private readonly Lock _lock = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public static string AccountKey(int userId) => AccountPrefix + userId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string AccountKey(string typedName) => "name:" + PasswordSignIn.NormalizeUsername(typedName);

    public bool IsLockedOut(string? ip, string account)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return IsLocked(account, now) || IsLocked(IpKey(ip), now) || !CanTrack(account, now) || !CanTrack(IpKey(ip), now);
        }
    }

    /// <summary>Counts a failure. Returns true when the account or the IP is now locked out, or the failure couldn't be counted.</summary>
    public bool RecordFailure(string? ip, string account, SigninSettings settings) => RecordFailure(ip, account, settings, out _);

    /// <summary>
    /// Counts a failure, as <see cref="RecordFailure(string?, string, SigninSettings)"/>, and says which key this failure
    /// locked (<paramref name="locked"/>): the account, the address, both, or <see cref="SignInLock.Untracked"/> when it
    /// couldn't be counted. A key that was already locked isn't reported again.
    /// </summary>
    public bool RecordFailure(string? ip, string account, SigninSettings settings, out SignInLock locked)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (now - _lastPrune >= PruneInterval)
            {
                Prune(now);
            }

            var ipKey = IpKey(ip);
            var (accountBefore, ipBefore) = (IsLocked(account, now), IsLocked(ipKey, now));
            var counted = Add(account, settings.MaxAttempts, settings.LockoutLength, now) &
                          Add(ipKey, settings.MaxAttempts * IpMultiplier, settings.LockoutLength, now);
            var (accountLocked, ipLocked) = (IsLocked(account, now), IsLocked(ipKey, now));
            locked = (accountLocked && !accountBefore ? SignInLock.Account : SignInLock.None) |
                     (ipLocked && !ipBefore ? SignInLock.Address : SignInLock.None) |
                     (counted ? SignInLock.None : SignInLock.Untracked);
            return !counted || accountLocked || ipLocked;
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

    internal int FailureCount(string key)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(key, out var entry) ? entry.Failures.Count : 0;
        }
    }

    private static bool IsEvictable(string key) => !key.StartsWith(AccountPrefix, StringComparison.Ordinal);

    private bool IsLocked(string? key, DateTimeOffset now) =>
        key is not null && _entries.TryGetValue(key, out var entry) && entry.LockedUntil > now;

    // Whether a failure for this key could be counted: it's tracked already, never capped, or there's room (making
    // room if an unlocked key can go).
    private bool CanTrack(string? key, DateTimeOffset now) =>
        key is null || !IsEvictable(key) || _entries.ContainsKey(key) || _order.Count < maxTracked || EvictOne(now);

    /// <summary>Counts a failure for <paramref name="key"/>; false when it couldn't be tracked.</summary>
    private bool Add(string? key, int limit, TimeSpan lockout, DateTimeOffset now)
    {
        if (key is null)
        {
            return true;
        }

        if (_entries.TryGetValue(key, out var entry))
        {
            if (entry.Node is { } node)
            {
                _order.Remove(node);
                _order.AddLast(node);
            }
        }
        else
        {
            if (!CanTrack(key, now))
            {
                return false;
            }

            entry = new Entry(IsEvictable(key) ? _order.AddLast(key) : null);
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

        return true;
    }

    // Removes the least recently failed evictable key that isn't locked out, looking at a bounded number of keys.
    // Locked keys it passes move to the back, so the next search starts with other keys.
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
        if (_entries.Remove(key, out var entry) && entry.Node is { } node)
        {
            _order.Remove(node);
        }
    }

    private static string? IpKey(string? ip) => string.IsNullOrEmpty(ip) ? null : "ip:" + ip;

    private sealed class Entry(LinkedListNode<string>? node)
    {
        /// <summary>Position in the eviction order; null for known accounts, which are never evicted.</summary>
        public LinkedListNode<string>? Node { get; } = node;

        public List<DateTimeOffset> Failures { get; } = [];

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
