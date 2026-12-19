using System.Globalization;
using HomePort.Integrations.UptimeKuma;

namespace HomePort.Web.Homepage.Widgets.UptimeKuma;

/// <summary>
/// The card's JSON and the compat route's data: each monitor's name, type, status and response time, nothing else
/// (a monitored URL or host name can carry credentials or name internal hosts).
/// </summary>
internal static class UptimeKumaCard
{
    public const int MaxMonitors = 100;

    /// <summary>The card. A reading that failed for another reason than a refused key is thrown, so the card shows "couldn't be reached" (502).</summary>
    public static object Build(UptimeKumaReading reading, UptimeKumaSettings settings)
    {
        if (reading.Outcome is UpstreamOutcome.BadAnswer or UpstreamOutcome.Unreachable)
        {
            throw new HttpRequestException("Uptime Kuma didn't return readable metrics.");
        }

        var refused = reading.Outcome == UpstreamOutcome.Refused;
        var monitors = reading.Monitors.OrderBy(m => Severity(m.Status)).ToList();
        var hidden = monitors.Count - MaxMonitors;
        return new
        {
            title = settings.Header,
            showTitle = settings.HeaderToggle,
            compact = settings.Compact,
            failure = refused ? HomepageCardFailure.Credentials : null,
            problem = refused ? "Uptime Kuma didn't accept the API key." : null,
            summary = refused ? null : Summary(reading.Monitors),
            empty = !refused && monitors.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            monitors = monitors.Take(MaxMonitors).Select(m => Row(m, settings.ShowLatency)).ToList(),
        };
    }

    /// <summary>The compat route's <c>data</c>: the monitors and the display options.</summary>
    public static object Compat(UptimeKumaReading reading, UptimeKumaSettings settings) => new
    {
        monitors = reading.Monitors.Select(m => new { name = m.Name, type = m.Type, status = m.Status, statusText = StatusText(m.Status), latency = m.ResponseTimeMs }).ToList(),
        options = new
        {
            title = settings.Header,
            titleToggle = settings.HeaderToggle,
            compact = settings.Compact,
            showLatency = settings.ShowLatency,
        },
    };

    private static object Row(UptimeKumaMonitor monitor, bool showLatency)
    {
        var name = string.IsNullOrWhiteSpace(monitor.Name) ? "(unnamed)" : monitor.Name;
        return new
        {
            name,
            type = monitor.Type,
            status = StatusText(monitor.Status),
            symbol = Symbol(monitor.Status),
            label = $"{name}: {StatusText(monitor.Status)}",
            latency = showLatency && monitor.ResponseTimeMs is { } ms ? Milliseconds(ms) : null,
            up = monitor.Status == 1,
            down = monitor.Status == 0,
            pending = monitor.Status == 2,
            maintenance = monitor.Status == 3,
        };
    }

    /// <summary>A shape per status, so the tiles don't tell them apart by colour alone.</summary>
    internal static string Symbol(int? status) => status switch
    {
        0 => "✕",
        1 => "✓",
        2 => "!",
        3 => "‖",
        _ => "?",
    };

    private static string Summary(IReadOnlyList<UptimeKumaMonitor> monitors)
    {
        var up = monitors.Count(m => m.Status == 1);
        var down = monitors.Count(m => m.Status == 0);
        var others = monitors.Count - up - down;
        var text = $"{up} up · {down} down";
        return others > 0 ? $"{text} · {others} other" : text;
    }

    /// <summary>Down first, then pending, unknown, maintenance and up; Uptime Kuma's order within each.</summary>
    private static int Severity(int? status) => status switch
    {
        0 => 0,
        2 => 1,
        null => 2,
        3 => 3,
        _ => 4,
    };

    internal static string StatusText(int? status) => status switch
    {
        0 => "Down",
        1 => "Up",
        2 => "Pending",
        3 => "Maintenance",
        _ => "Unknown",
    };

    internal static string Milliseconds(double ms) =>
        ms >= 10_000 ? (ms / 1000).ToString("0", CultureInfo.InvariantCulture) + " s"
        : ms >= 1000 ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : Math.Round(ms).ToString("0", CultureInfo.InvariantCulture) + " ms";
}
