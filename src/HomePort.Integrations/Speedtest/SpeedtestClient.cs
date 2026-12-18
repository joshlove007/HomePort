using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomePort.Integrations.Speedtest;

/// <summary>
/// Speedtest-Tracker's legacy "latest result" endpoint, <c>GET api/speedtest/latest</c>: no authentication, a JSON
/// object whose <c>data</c> holds the latest test (download and upload in Mbit/s, ping in ms, <c>created_at</c>). The
/// original henrywhitaker3 version also returns <c>average</c>, <c>maximum</c> and <c>minimum</c>.
/// </summary>
public sealed class SpeedtestClient(HttpClient http)
{
    public const string LatestPath = "api/speedtest/latest";

    /// <summary>The answer is a few hundred bytes; anything much bigger isn't Speedtest-Tracker.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>
    /// The latest result. Throws <see cref="HttpRequestException"/>, <see cref="IOException"/> or an
    /// <see cref="OperationCanceledException"/> when the app can't be reached or doesn't finish answering within the
    /// client's timeout; an answer that isn't a usable result has no body.
    /// </summary>
    public async Task<SpeedtestAnswer> GetLatestAsync(CancellationToken cancellationToken)
    {
        // HttpClient.Timeout stops at the headers with ResponseHeadersRead; this one also covers reading the body, so a
        // tracker that sends headers and then stalls can't hold the call open.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestPath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return new SpeedtestAnswer(response.StatusCode, null);
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = await ReadAtMostAsync(stream, MaxResponseBytes, timeout.Token);
            return new SpeedtestAnswer(response.StatusCode, bytes is null ? null : Parse(bytes));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Anything that goes wrong reading the body (a compressed body that doesn't decompress throws different
            // exceptions per encoding and runtime, a dropped connection) means there's no result.
            return new SpeedtestAnswer(response.StatusCode, null);
        }
    }

    /// <summary>The body as a JSON object, or null when it's not one.</summary>
    internal static JsonElement? Parse(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadAtMostAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

/// <summary>What Speedtest-Tracker answered: the status, and the JSON object when it was a usable 2xx answer.</summary>
public sealed record SpeedtestAnswer(HttpStatusCode Status, JsonElement? Body);
