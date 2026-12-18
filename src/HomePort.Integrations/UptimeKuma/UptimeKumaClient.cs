using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace HomePort.Integrations.UptimeKuma;

/// <summary>A monitor as Uptime Kuma's metrics describe it. <see cref="Status"/>: 0 down, 1 up, 2 pending, 3 maintenance.</summary>
public sealed record UptimeKumaMonitor(string Name, string Type, int? Status, double? ResponseTimeMs);

/// <summary>What Uptime Kuma answered: the status, and the monitors when it was a readable 2xx metrics page.</summary>
public sealed record UptimeKumaAnswer(HttpStatusCode Status, IReadOnlyList<UptimeKumaMonitor>? Monitors);

/// <summary>
/// Uptime Kuma's Prometheus endpoint, <c>GET metrics</c>, from its public wiki ("Prometheus Integration", "Prometheus
/// API Keys"): HTTP basic authentication with an empty user name and the API key as the password. Each monitor has a
/// <c>monitor_status</c> and a <c>monitor_response_time</c> sample labelled with <c>monitor_name</c>,
/// <c>monitor_type</c>, <c>monitor_url</c>, <c>monitor_hostname</c> and <c>monitor_port</c> (and <c>monitor_id</c> in
/// newer versions). Only the name, type, status and response time leave this class: a monitored URL can carry
/// credentials.
/// </summary>
public sealed class UptimeKumaClient(HttpClient http)
{
    public const string MetricsPath = "metrics";

    /// <summary>A few hundred bytes per monitor plus the process metrics; far more than any real install sends.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public const int MaxMonitors = 1000;

    private static readonly HashSet<string> Wanted = new(StringComparer.Ordinal) { "monitor_status", "monitor_response_time" };

    private static readonly string[] IdentityLabels = ["monitor_name", "monitor_type", "monitor_url", "monitor_hostname", "monitor_port"];

    /// <summary>
    /// The monitors. Throws <see cref="HttpRequestException"/> when Uptime Kuma can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't finish answering in time; an answer that isn't a
    /// readable metrics page has no monitors.
    /// </summary>
    public async Task<UptimeKumaAnswer> GetMonitorsAsync(string? apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MetricsPath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + apiKey)));
        }

        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new UptimeKumaAnswer(answer.Status, answer.Body is null ? null : Monitors(Encoding.UTF8.GetString(answer.Body)));
    }

    /// <summary>The monitors in a metrics page, in the order they first appear; null when no line of it is a metric at all.</summary>
    internal static List<UptimeKumaMonitor>? Monitors(string text)
    {
        var samples = PrometheusText.Parse(text, Wanted, MaxMonitors * 4, out var validLines);
        if (validLines == 0)
        {
            return null;
        }

        var order = new List<string>();
        var monitors = new Dictionary<string, UptimeKumaMonitor>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            var key = Identity(sample.Labels);
            if (!monitors.TryGetValue(key, out var monitor))
            {
                if (monitors.Count >= MaxMonitors)
                {
                    continue;
                }

                monitor = new UptimeKumaMonitor(Label(sample.Labels, "monitor_name"), Label(sample.Labels, "monitor_type"), null, null);
                order.Add(key);
            }

            monitors[key] = sample.Name == "monitor_status"
                ? monitor with { Status = StatusOf(sample.Value) }
                : monitor with { ResponseTimeMs = double.IsFinite(sample.Value) && sample.Value >= 0 ? sample.Value : null };
        }

        return [.. order.Select(key => monitors[key])];
    }

    private static int? StatusOf(double value) => value is 0 or 1 or 2 or 3 ? (int)value : null;

    /// <summary>
    /// A monitor's id when Uptime Kuma sends one, else everything that tells two monitors apart, in full (the parser
    /// already bounds each label), so two monitors that only differ late in a long URL stay two monitors.
    /// </summary>
    private static string Identity(IReadOnlyDictionary<string, string> labels) =>
        labels.TryGetValue("monitor_id", out var id)
            ? "id:" + id
            // Length-prefixed, so values holding the separator can't make two monitors look the same.
            : string.Concat(IdentityLabels.Select(name => labels.TryGetValue(name, out var value) ? $"{value.Length}:{value};" : "-;"));

    /// <summary>A label for display, cut to 200 characters.</summary>
    private static string Label(IReadOnlyDictionary<string, string> labels, string name)
    {
        var value = labels.TryGetValue(name, out var text) ? text : string.Empty;
        return value.Length > 200 ? value[..200] : value;
    }
}
