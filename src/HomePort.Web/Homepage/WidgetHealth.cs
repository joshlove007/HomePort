using System.Collections.Concurrent;

namespace HomePort.Web.Homepage;

/// <summary>
/// How each widget's data loads and connection tests went since HomePort started, kept in memory for the admin pages.
/// Only real reads count (<see cref="UpstreamReads"/>, <see cref="HomepageEndpoints.IsDataLoad"/>): a card that is off,
/// not set up, hidden from the caller or that skipped its read isn't a load, and nothing about the error is kept.
/// Every outcome belongs to the settings it was reached with (<see cref="WidgetPrints"/>), and says nothing about others.
/// </summary>
internal sealed class WidgetHealth(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, WidgetLoads> _loads = new(StringComparer.Ordinal);

    /// <summary>
    /// A data load ended. <paramref name="print"/> is of the settings it used; null when they were replaced meanwhile, so
    /// it's counted but doesn't decide the widget's status.
    /// </summary>
    public void Loaded(string type, bool ok, string? print)
    {
        var now = time.GetUtcNow().UtcDateTime;
        _loads.AddOrUpdate(type, _ => Next(new(null, null, 0, null, null)), (_, loads) => Next(loads));

        WidgetLoads Next(WidgetLoads loads)
        {
            var counted = ok ? loads with { LastSuccess = now } : loads with { LastFailure = now, Failures = loads.Failures + 1 };
            var outcome = print is null ? null : new WidgetOutcome(!ok, print);
            return outcome is null ? counted : counted with { Load = outcome, Latest = outcome };
        }
    }

    /// <summary>
    /// What Test connection found with the saved settings: whether the app answers, so it decides the widget's status.
    /// It isn't a load, so what is known about loads stays as it is.
    /// </summary>
    public void Tested(string type, bool ok, string print)
    {
        var outcome = new WidgetOutcome(!ok, print);
        _loads.AddOrUpdate(type, _ => new(null, null, 0, null, outcome), (_, loads) => loads with { Latest = outcome });
    }

    /// <summary>Every widget type that loaded (or tried to) or was tested since HomePort started.</summary>
    public IReadOnlyDictionary<string, WidgetLoads> Snapshot() => new Dictionary<string, WidgetLoads>(_loads, StringComparer.Ordinal);
}

/// <summary>How a load or test went with the settings <paramref name="Print"/> stands for.</summary>
internal sealed record WidgetOutcome(bool Failing, string Print);

/// <param name="Failures">Failed loads since HomePort started.</param>
/// <param name="Load">The latest load (recorded as it ends, so two loads in the same instant still order right).</param>
/// <param name="Latest">The latest load or test.</param>
internal sealed record WidgetLoads(DateTime? LastSuccess, DateTime? LastFailure, int Failures, WidgetOutcome? Load, WidgetOutcome? Latest)
{
    public bool Failing => Latest?.Failing == true;

    /// <summary>
    /// Whether the widget fails with the settings it has now (<paramref name="print"/>), or null when nothing was
    /// loaded or tested with exactly those.
    /// </summary>
    public bool? FailingWith(string? print) => Latest is { } latest && latest.Print == print ? latest.Failing : null;

    /// <summary>The same for data loads alone.</summary>
    public bool? LoadFailingWith(string? print) => Load is { } load && load.Print == print ? load.Failing : null;
}
