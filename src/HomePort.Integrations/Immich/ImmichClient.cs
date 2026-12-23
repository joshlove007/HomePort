using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.Immich;

/// <summary>How many photos and videos Immich holds, and the bytes they take.</summary>
public sealed record ImmichStatistics(long Photos, long Videos, long UsageBytes);

/// <summary>What Immich answered: the status, and the statistics when it was a readable 2xx answer.</summary>
public sealed record ImmichAnswer(HttpStatusCode Status, ImmichStatistics? Statistics);

/// <summary>
/// Immich's server statistics (immich.app API reference, "getServerStatistics"): <c>GET api/server/statistics</c>
/// with an API key in <c>x-api-key</c>; it needs an admin's key. Older Immich named it
/// <c>api/server-info/statistics</c>, which is asked when the new path isn't there.
/// </summary>
public sealed class ImmichClient(HttpClient http)
{
    public const string StatisticsPath = "api/server/statistics";

    public const string OldStatisticsPath = "api/server-info/statistics";

    // The answer lists every user's usage: generous for a large family or a small business.
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>
    /// The statistics. Throws <see cref="HttpRequestException"/> when Immich can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<ImmichAnswer> GetStatisticsAsync(string? apiKey, CancellationToken cancellationToken)
    {
        var answer = await SendAsync(StatisticsPath, apiKey, cancellationToken);
        if (answer.Status == HttpStatusCode.NotFound)
        {
            answer = await SendAsync(OldStatisticsPath, apiKey, cancellationToken);
        }

        return new ImmichAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    private async Task<CappedAnswer> SendAsync(string path, string? apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Add("x-api-key", apiKey);
        }

        return await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }

    /// <summary>The counts in an answer; null when it isn't <c>{"photos": n, "videos": n, "usage": n}</c>.</summary>
    internal static ImmichStatistics? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && Count(root, "photos") is { } photos && Count(root, "videos") is { } videos && Count(root, "usage") is { } usage
                ? new ImmichStatistics(photos, videos, usage)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long? Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0 ? count : null;
}
