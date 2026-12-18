using System.Collections.Concurrent;

namespace HomePort.Web.Homepage;

/// <summary>
/// How each widget's data loads went since HomePort started, kept in memory for the admin Overview. Only real loads
/// count: a card that is off, not set up or hidden from the caller isn't a load, and nothing about the error is kept.
/// </summary>
internal sealed class WidgetHealth(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, WidgetLoads> _loads = new(StringComparer.Ordinal);

    public void Succeeded(string type)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(now, null, 0), (_, loads) => loads with { LastSuccess = now });
    }

    public void Failed(string type)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(null, now, 1), (_, loads) => loads with { LastFailure = now, Failures = loads.Failures + 1 });
    }

    /// <summary>Every widget type that loaded (or tried to) since HomePort started.</summary>
    public IReadOnlyDictionary<string, WidgetLoads> Snapshot() => new Dictionary<string, WidgetLoads>(_loads, StringComparer.Ordinal);
}

/// <param name="Failures">Failed loads since HomePort started.</param>
internal sealed record WidgetLoads(DateTime? LastSuccess, DateTime? LastFailure, int Failures)
{
    /// <summary>Its latest load failed.</summary>
    public bool Failing => LastFailure is { } failed && (LastSuccess is not { } succeeded || failed >= succeeded);
}
