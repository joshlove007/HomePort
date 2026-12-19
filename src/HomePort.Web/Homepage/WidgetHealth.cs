using System.Collections.Concurrent;

namespace HomePort.Web.Homepage;

/// <summary>
/// How each widget's data loads went since HomePort started, kept in memory for the admin Overview. Only real reads
/// count (<see cref="UpstreamReads"/>, <see cref="HomepageEndpoints.IsDataLoad"/>): a card that is off, not set up,
/// hidden from the caller or that skipped its read isn't a load, and nothing about the error is kept.
/// </summary>
internal sealed class WidgetHealth(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, WidgetLoads> _loads = new(StringComparer.Ordinal);

    public void Succeeded(string type)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(now, null, 0, Failing: false), (_, loads) => loads with { LastSuccess = now, Failing = false });
    }

    public void Failed(string type)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(null, now, 1, Failing: true),
            (_, loads) => loads with { LastFailure = now, Failures = loads.Failures + 1, Failing = true });
    }

    /// <summary>Every widget type that loaded (or tried to) since HomePort started.</summary>
    public IReadOnlyDictionary<string, WidgetLoads> Snapshot() => new Dictionary<string, WidgetLoads>(_loads, StringComparer.Ordinal);
}

/// <param name="Failures">Failed loads since HomePort started.</param>
/// <param name="Failing">The latest load failed (recorded as it happens, so two loads in the same instant still order right).</param>
internal sealed record WidgetLoads(DateTime? LastSuccess, DateTime? LastFailure, int Failures, bool Failing);
