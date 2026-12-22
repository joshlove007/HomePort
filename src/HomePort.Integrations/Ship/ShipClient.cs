using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace HomePort.Integrations.Ship;

/// <summary>
/// What the card shows from SHIP's metrics; a value is null when SHIP didn't send it (an older or newer SHIP, or a
/// broker without its own counters). The counters are SHIP's totals since it started, as Prometheus counters are.
/// </summary>
/// <param name="SignIns">
/// Completed sign-ins, every method together: only <c>ship_sign_ins_total{outcome="success"}</c>. <c>next_step</c> is a
/// sign-in still waiting for its authenticator code and isn't counted.
/// </param>
/// <param name="PasswordResets">
/// New passwords set after a forgotten one (<c>ship_recovery_resets_total{outcome="success"}</c>), not the recovery
/// proofs in <c>ship_recoveries_total</c>.
/// </param>
public sealed record ShipMetrics(bool? BrokerConnected, long? ActiveSessions, double? SignIns, double? PasswordResets);

/// <summary>What SHIP answered: the status, and the metrics when it was a readable 2xx page of SHIP's metrics.</summary>
public sealed record ShipAnswer(HttpStatusCode Status, ShipMetrics? Metrics);

/// <summary>
/// SHIP's Prometheus endpoint, <c>GET metrics</c> (SHIP's integration contract, version 1). SHIP serves it only when
/// <c>Ship__Metrics__Enabled</c> is on (404 otherwise) and protected by a bearer token (the <c>ship_metrics_token</c>
/// Docker secret or <c>Ship__Metrics__TokenFile</c>), allowed networks or both: 401 without the right token, 403 from
/// elsewhere. A request that came through a reverse proxy never counts as from an allowed network, so in practice the
/// token is needed. Only aggregate gauges and counters with fixed labels are read; nothing here can name a person.
/// </summary>
public sealed class ShipClient(HttpClient http)
{
    public const string MetricsPath = "metrics";

    public const string ReadyPath = "healthz/ready";

    /// <summary>SHIP's whole page is a few kilobytes.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>SHIP's own limits for a metrics token.</summary>
    public const int MinTokenLength = 16;

    public const int MaxTokenLength = 4096;

    private const int MaxSamples = 500;

    private static readonly HashSet<string> Wanted = new(StringComparer.Ordinal)
    {
        "ship_broker_connected", "ship_active_sessions", "ship_sign_ins_total", "ship_recovery_resets_total",
    };

    /// <summary>
    /// SHIP's metrics, sending <paramref name="token"/> as a bearer token when there is one (none relies on SHIP's
    /// allowed networks). Throws <see cref="HttpRequestException"/> when SHIP can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't finish answering in time.
    /// </summary>
    public async Task<ShipAnswer> GetMetricsAsync(string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MetricsPath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new ShipAnswer(answer.Status, answer.Body is null ? null : Parse(Encoding.UTF8.GetString(answer.Body)));
    }

    /// <summary>
    /// SHIP's open readiness check, <c>GET healthz/ready</c> (integration contract version 1): 200 while its broker is
    /// connected, 503 while it isn't. Null for any other answer (an older SHIP without it). No token is sent. Throws
    /// like <see cref="GetMetricsAsync"/> when SHIP can't be reached.
    /// </summary>
    public async Task<bool?> GetBrokerReadyAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReadyPath);
        var answer = await CappedResponse.SendAsync(http, request, 4 * 1024, cancellationToken);
        return answer.Status switch
        {
            HttpStatusCode.OK => true,
            HttpStatusCode.ServiceUnavailable => false,
            _ => null,
        };
    }

    /// <summary>
    /// Whether <paramref name="token"/> is a metrics token SHIP could accept: 16 to 4096 letters, digits and
    /// <c>-._~+/=</c> (a bearer token's characters). Anything else is never sent.
    /// </summary>
    public static bool IsUsableToken(string? token) =>
        token is { Length: >= MinTokenLength and <= MaxTokenLength } &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '=');

    /// <summary>The card's values from a metrics page; null when the page has none of SHIP's metrics (it isn't SHIP).</summary>
    internal static ShipMetrics? Parse(string text)
    {
        var samples = PrometheusText.Parse(text, Wanted, MaxSamples, out _);
        if (samples.Count == 0)
        {
            return null;
        }

        return new ShipMetrics(
            Gauge(samples, "ship_broker_connected") is { } connected ? connected >= 1 : null,
            Gauge(samples, "ship_active_sessions") is { } sessions ? (long)sessions : null,
            Successes(samples, "ship_sign_ins_total"),
            Successes(samples, "ship_recovery_resets_total"));
    }

    /// <summary>The first sample without labels, when it's a usable count (finite, not negative).</summary>
    private static double? Gauge(List<PrometheusSample> samples, string name) =>
        samples.FirstOrDefault(s => s.Name == name && s.Labels.Count == 0) is { } sample && Usable(sample.Value) ? Math.Floor(sample.Value) : null;

    /// <summary>The sum of a counter's <c>outcome="success"</c> samples; null when it has none or one isn't a usable count.</summary>
    private static double? Successes(List<PrometheusSample> samples, string name)
    {
        var successes = samples.Where(s => s.Name == name && s.Labels.TryGetValue("outcome", out var outcome) && outcome == "success").ToList();
        return successes.Count > 0 && successes.All(s => Usable(s.Value)) ? successes.Sum(s => Math.Floor(s.Value)) : null;
    }

    private static bool Usable(double value) => double.IsFinite(value) && value is >= 0 and <= 1e15;
}
