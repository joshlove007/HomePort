using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HomePort.Integrations.AdGuard;

/// <summary>An AdGuard Home answer: its status and, for a 2xx with a readable JSON object, the body. A 2xx without a body was unreadable.</summary>
public sealed record AdGuardReply(HttpStatusCode Status, JsonElement? Body)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300 && Body is not null;
}

/// <summary>An AdGuard Home account. The password is only sent in the Authorization header and hashed into cache keys.</summary>
public sealed record AdGuardCredentials(string Username, string Password);

/// <summary>
/// AdGuard Home's HTTP API, from its public OpenAPI description: <c>GET /control/stats</c> (query counts, average
/// processing time, top lists) and <c>GET /control/filtering/status</c> (whether filtering is on, the filter lists),
/// with HTTP basic authentication when AdGuard Home has users. Make one per call with
/// <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class AdGuardClient(HttpClient http)
{
    /// <summary>Largest body read: the filtering status includes the custom rules, which can be long.</summary>
    public const int MaxBodyBytes = 4 * 1024 * 1024;

    public Task<AdGuardReply> GetStatsAsync(AdGuardCredentials? credentials, CancellationToken cancellationToken) =>
        GetAsync("control/stats", credentials, cancellationToken);

    public Task<AdGuardReply> GetFilteringStatusAsync(AdGuardCredentials? credentials, CancellationToken cancellationToken) =>
        GetAsync("control/filtering/status", credentials, cancellationToken);

    private async Task<AdGuardReply> GetAsync(string path, AdGuardCredentials? credentials, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (credentials is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.Username}:{credentials.Password}")));
        }

        // The whole call, body included, within the client's timeout: with ResponseHeadersRead, HttpClient.Timeout
        // stops counting once the headers are in.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            return new AdGuardReply(response.StatusCode, null);
        }

        try
        {
            return new AdGuardReply(response.StatusCode, await ReadJsonAsync(response, deadline.Token));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Too large, broken compression, not JSON, repeated keys: whatever the body did wrong, it's unreadable.
            return new AdGuardReply(response.StatusCode, null);
        }
    }

    private static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
    }
}
