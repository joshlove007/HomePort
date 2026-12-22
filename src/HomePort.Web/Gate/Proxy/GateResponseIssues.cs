using System.Collections.Concurrent;

namespace HomePort.Web.Gate.Proxy;

/// <summary>Something the gate fixed or refused in an app's response, counted for the admin page.</summary>
internal enum GateIssue
{
    /// <summary>A <c>Set-Cookie</c> for one of HomePort's own credential cookies, dropped.</summary>
    DroppedCookie,

    /// <summary>A <c>Content-Security-Policy</c> the framing rewrite couldn't read, left as it was.</summary>
    UnreadablePolicy,

    /// <summary>Path mode: a <c>__Host-</c> cookie (it needs <c>Path=/</c>, all of HomePort's origin), dropped.</summary>
    HostCookie,
}

/// <summary>
/// <see cref="GateIssue"/>s per app in the current hour, like <see cref="GateDenials"/>. <see cref="Count"/> says when it
/// is the first of the hour, so the warning in the log is written at most once an hour per app and kind.
/// </summary>
internal sealed class GateResponseIssues(TimeProvider time)
{
    private readonly ConcurrentDictionary<(int AppId, GateIssue Issue), Counter> _counters = new();
    private readonly ConcurrentDictionary<(int AppId, GateIssue Issue), bool> _seen = new();

    /// <summary>True only the first time ever (for this run) an app has this issue: for warnings logged once per app.</summary>
    public bool First(int appId, GateIssue issue) => _seen.TryAdd((appId, issue), true);

    /// <summary>Counts one; true when it's the first this hour.</summary>
    public bool Count(int appId, GateIssue issue)
    {
        var hour = Hour();
        return _counters.AddOrUpdate((appId, issue), _ => new Counter(hour, 1),
            (_, current) => current.Hour == hour ? current with { Count = current.Count + 1 } : new Counter(hour, 1)).Count == 1;
    }

    public int ThisHour(int appId, GateIssue issue) =>
        _counters.TryGetValue((appId, issue), out var counter) && counter.Hour == Hour() ? counter.Count : 0;

    private long Hour() => time.GetUtcNow().ToUnixTimeSeconds() / 3600;

    private sealed record Counter(long Hour, int Count);
}
