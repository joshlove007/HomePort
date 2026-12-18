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
/// counts against the same limit), otherwise <c>name:&lt;what was typed&gt;</c>.
/// </remarks>
internal sealed class SignInThrottle(TimeProvider time)
{
    private const int IpMultiplier = 3;
    private const int MaxTracked = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public static string AccountKey(int userId) => "id:" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string AccountKey(string typedName) => "name:" + typedName.Trim().ToLowerInvariant();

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
            if (_entries.Count > MaxTracked)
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
                _entries.Remove(account);
            }
        }
    }

    /// <summary>Drops entries with no recent failures and no running lockout.</summary>
    internal void Prune(DateTimeOffset now)
    {
        lock (_lock)
        {
            foreach (var (key, entry) in _entries.ToList())
            {
                entry.Failures.RemoveAll(t => now - t > Window);
                if (entry.Failures.Count == 0 && entry.LockedUntil <= now)
                {
                    _entries.Remove(key);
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

        if (!_entries.TryGetValue(key, out var entry))
        {
            _entries[key] = entry = new Entry();
        }

        entry.Failures.RemoveAll(t => now - t > Window);
        entry.Failures.Add(now);
        if (entry.Failures.Count >= limit && lockout > TimeSpan.Zero)
        {
            entry.LockedUntil = now + lockout;
        }
    }

    private static string? IpKey(string? ip) => string.IsNullOrEmpty(ip) ? null : "ip:" + ip;

    private sealed class Entry
    {
        public List<DateTimeOffset> Failures { get; } = [];

        public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
