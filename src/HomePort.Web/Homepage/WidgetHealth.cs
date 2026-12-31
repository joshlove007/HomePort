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
        _loads.AddOrUpdate(type, _ => new(now, null, 0, Failing: false, now), (_, loads) => loads with { LastSuccess = now, Failing = false, AsOf = now });
    }

    public void Failed(string type)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(null, now, 1, Failing: true, now),
            (_, loads) => loads with { LastFailure = now, Failures = loads.Failures + 1, Failing = true, AsOf = now });
    }

    /// <summary>
    /// What Test connection found with the saved settings: whether the app answers, so it decides the widget's status.
    /// It isn't a load, so the times and counts of loads stay as they are.
    /// </summary>
    public void Tested(string type, bool ok)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => new(null, null, 0, Failing: !ok, now), (_, loads) => loads with { Failing = !ok, AsOf = now });
    }

    /// <summary>
    /// Only how often the widget refreshes was saved just now: what was known with the settings saved
    /// <paramref name="before"/> that still holds.
    /// </summary>
    public void StillHolds(string type, DateTime? before)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (_loads.TryGetValue(type, out var loads) && loads.Holds(before))
        {
            _loads.TryUpdate(type, loads with { AsOf = now }, loads);
        }
    }

    /// <summary>Every widget type that loaded (or tried to) since HomePort started.</summary>
    public IReadOnlyDictionary<string, WidgetLoads> Snapshot() => new Dictionary<string, WidgetLoads>(_loads, StringComparer.Ordinal);
}

/// <param name="Failures">Failed loads since HomePort started.</param>
/// <param name="Failing">The latest load or test failed (recorded as it happens, so two loads in the same instant still order right).</param>
/// <param name="AsOf">When the latest load or test was.</param>
internal sealed record WidgetLoads(DateTime? LastSuccess, DateTime? LastFailure, int Failures, bool Failing, DateTime AsOf)
{
    /// <summary>
    /// Whether this still says something about the widget: its settings (last saved at <paramref name="settingsSaved"/>)
    /// haven't changed since, as they do when the address of an app that couldn't be reached is corrected.
    /// </summary>
    public bool Holds(DateTime? settingsSaved) => settingsSaved is null || settingsSaved <= AsOf;
}
