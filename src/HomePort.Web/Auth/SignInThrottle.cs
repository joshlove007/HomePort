namespace HomePort.Web.Auth;

/// <summary>
/// Server-side sign-in rate limit (docs/spec/auth-and-sso.md §2.7, §9.4), kept in memory. Failures are counted per
/// user name and per client IP over a sliding window; at <see cref="SigninSettings.LoginAttempts"/> failures for a
/// name (or three times that for an IP, which may be a whole household) further attempts are refused for
/// <see cref="SigninSettings.LoginLockoutMs"/> after the last failure.
/// </summary>
internal sealed class SignInThrottle(TimeProvider time)
{
    private const int IpMultiplier = 3;
    private const int MaxTracked = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public bool IsLockedOut(string? ip, string? username, SigninSettings settings)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return IsLocked(UserKey(username), settings.MaxAttempts, settings, now) ||
                   IsLocked(IpKey(ip), settings.MaxAttempts * IpMultiplier, settings, now);
        }
    }

    /// <summary>Counts a failure. Returns true when this failure starts a lockout.</summary>
    public bool RecordFailure(string? ip, string? username, SigninSettings settings)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_failures.Count > MaxTracked)
            {
                Prune(now);
            }

            Add(UserKey(username), now);
            Add(IpKey(ip), now);
            return IsLocked(UserKey(username), settings.MaxAttempts, settings, now) ||
                   IsLocked(IpKey(ip), settings.MaxAttempts * IpMultiplier, settings, now);
        }
    }

    /// <summary>A successful sign-in clears the name's failures (not the IP's).</summary>
    public void RecordSuccess(string? username)
    {
        lock (_lock)
        {
            if (UserKey(username) is { } key)
            {
                _failures.Remove(key);
            }
        }
    }

    private bool IsLocked(string? key, int limit, SigninSettings settings, DateTimeOffset now)
    {
        if (key is null || !_failures.TryGetValue(key, out var list))
        {
            return false;
        }

        list.RemoveAll(t => now - t > Window);
        return list.Count >= limit && now - list[^1] < settings.LockoutLength;
    }

    private void Add(string? key, DateTimeOffset now)
    {
        if (key is null)
        {
            return;
        }

        if (!_failures.TryGetValue(key, out var list))
        {
            _failures[key] = list = [];
        }

        list.Add(now);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, list) in _failures.ToList())
        {
            list.RemoveAll(t => now - t > Window);
            if (list.Count == 0)
            {
                _failures.Remove(key);
            }
        }
    }

    private static string? UserKey(string? username) => string.IsNullOrWhiteSpace(username) ? null : "user:" + username.Trim().ToLowerInvariant();

    private static string? IpKey(string? ip) => string.IsNullOrEmpty(ip) ? null : "ip:" + ip;
}
