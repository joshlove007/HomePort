using System.Globalization;
using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.Netdata;

/// <summary>
/// What Netdata answered for one chart: the status, and the values (newest first, null where a point has no data) when
/// it was a readable 2xx array.
/// </summary>
public sealed record NetdataAnswer(HttpStatusCode Status, IReadOnlyList<double?>? Values);

/// <summary>
/// Netdata's REST API v1 data query, from its public documentation: <c>GET api/v1/data?chart=..&amp;dimensions=..&amp;after=-N
/// &amp;before=0&amp;points=P&amp;group=average&amp;format=array&amp;options=abs[,percentage]</c>. The <c>array</c> format adds up
/// the selected dimensions and answers a JSON array of numbers, newest first; <c>abs</c> turns negative dimensions
/// (outgoing traffic, disk writes) positive.
/// </summary>
public sealed class NetdataClient(HttpClient http)
{
    /// <summary>A few dozen numbers; anything much bigger isn't the answer to this query.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    public const int WindowSeconds = 120;

    public const int Points = 24;

    /// <summary>
    /// The metric's values over the last <see cref="WindowSeconds"/>, newest first. Throws <see cref="HttpRequestException"/>
    /// when Netdata can't be reached and <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<NetdataAnswer> GetSeriesAsync(NetdataMetric metric, CancellationToken cancellationToken)
    {
        if (!NetdataMetrics.IsChart(metric.Chart) || !NetdataMetrics.IsDimensions(metric.Dimensions))
        {
            throw new ArgumentException("The chart or dimensions aren't a valid Netdata name.", nameof(metric));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Query(metric), UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/json");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new NetdataAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    internal static string Query(NetdataMetric metric)
    {
        var query = $"api/v1/data?chart={Uri.EscapeDataString(metric.Chart)}";
        if (metric.Dimensions.Length > 0)
        {
            query += $"&dimensions={Uri.EscapeDataString(metric.Dimensions)}";
        }

        var options = metric.Percentage ? "abs,percentage" : "abs";
        return query + string.Create(CultureInfo.InvariantCulture,
            $"&after=-{WindowSeconds}&before=0&points={Points}&group=average&format=array&options={Uri.EscapeDataString(options)}");
    }

    /// <summary>
    /// The points of a JSON array, at most 1000, each a number or null (Netdata's null for a point without data, and
    /// anything else that isn't a finite number). Points are kept in place, so the first is always the newest. Null when
    /// it isn't an array.
    /// </summary>
    internal static List<double?>? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return [.. document.RootElement.EnumerateArray()
                .Take(1000)
                .Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value) ? value : (double?)null)];
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
