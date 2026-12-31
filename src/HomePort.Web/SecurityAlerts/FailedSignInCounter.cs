using HomePort.Web.Hosting;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// Failed sign-ins per account and per address over a sliding window, read from the audit log's <c>signin.failed</c>
/// entries (their own times, so a scan that catches up counts them as they happened). In memory and bounded.
/// </summary>
internal sealed class FailedSignInCounter
{
    private const int MaxKeys = 10_000;

    private readonly Dictionary<string, Queue<DateTime>> _failures = new(StringComparer.Ordinal);

    /// <summary>Counts one failure for <paramref name="key"/> at <paramref name="time"/>; returns how many it has within <paramref name="window"/>.</summary>
    public int Add(string key, DateTime time, TimeSpan window)
    {
        if (!_failures.TryGetValue(key, out var times))
        {
            if (_failures.Count >= MaxKeys)
            {
                Prune(time, window);
            }

            if (_failures.Count >= MaxKeys)
            {
                _failures.Remove(_failures.MinBy(pair => pair.Value.Count == 0 ? DateTime.MinValue : pair.Value.Last()).Key);
            }

            times = new Queue<DateTime>();
            _failures[key] = times;
        }

        times.Enqueue(time);
        Forget(times, time, window);
        return times.Count;
    }

    /// <summary>Forgets failures older than <paramref name="window"/>.</summary>
    public void Prune(DateTime now, TimeSpan window)
    {
        foreach (var (key, times) in _failures.ToList())
        {
            Forget(times, now, window);
            if (times.Count == 0)
            {
                _failures.Remove(key);
            }
        }
    }

    private static void Forget(Queue<DateTime> times, DateTime now, TimeSpan window)
    {
        while (times.Count > 0 && now - times.Peek() >= window)
        {
            times.Dequeue();
        }

        // From a clock that ran ahead they'd never get old, and keep later ones from it. When they really happened isn't
        // known, so they count from now: rather one alert too many than one too few.
        if (times.Count > 0 && ClockAhead.IsAhead(times.Peek(), now))
        {
            for (var left = times.Count; left > 0; left--)
            {
                var time = times.Dequeue();
                times.Enqueue(ClockAhead.IsAhead(time, now) ? now : time);
            }
        }
    }
}
