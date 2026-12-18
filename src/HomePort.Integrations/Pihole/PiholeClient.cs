using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace HomePort.Integrations.Pihole;

/// <summary>A Pi-hole answer: its status and, for a 2xx with a readable JSON object, the body. A 2xx without a body was unreadable.</summary>
public sealed record PiholeReply(HttpStatusCode Status, JsonElement? Body)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300 && Body is not null;
}

/// <summary>
/// Pi-hole v6's REST API, from its public documentation (docs.pi-hole.net/api): <c>POST /api/auth</c> trades the
/// password (or an app password) for a session id, which goes in the <c>X-FTL-SID</c> header, never the URL;
/// <c>DELETE /api/auth</c> ends the session; <c>/api/stats/summary</c> and <c>/api/stats/top_domains</c> are the
/// numbers. A Pi-hole without a password needs no session. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class PiholeClient(HttpClient http)
{
    /// <summary>Largest body read; the summary and a top list are a few KB.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    public const string SidHeader = "X-FTL-SID";

    /// <summary>Signs in. The session id is in <c>session.sid</c> of the body; 401 is a wrong password, 429 too many tries.</summary>
    public Task<PiholeReply> LoginAsync(string password, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/auth") { Content = JsonContent.Create(new { password }) };
        return SendAsync(request, cancellationToken);
    }

    /// <summary>Ends the session, so it doesn't hold one of Pi-hole's few session slots until it expires.</summary>
    public async Task LogoutAsync(string sid, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Delete, "api/auth", sid);
        using var deadline = Deadline(cancellationToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
    }

    public Task<PiholeReply> GetSummaryAsync(string? sid, CancellationToken cancellationToken) =>
        SendAsync(Request(HttpMethod.Get, "api/stats/summary", sid), cancellationToken);

    public Task<PiholeReply> GetTopBlockedAsync(string? sid, int count, CancellationToken cancellationToken) =>
        SendAsync(Request(HttpMethod.Get, $"api/stats/top_domains?blocked=true&count={count}", sid), cancellationToken);

    private static HttpRequestMessage Request(HttpMethod method, string path, string? sid)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (sid is not null)
        {
            request.Headers.TryAddWithoutValidation(SidHeader, sid);
        }

        return request;
    }

    private async Task<PiholeReply> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            using var deadline = Deadline(cancellationToken);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new PiholeReply(response.StatusCode, null);
            }

            try
            {
                return new PiholeReply(response.StatusCode, await ReadJsonAsync(response, deadline.Token));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Too large, broken compression, not JSON, repeated keys: whatever the body did wrong, it's unreadable.
                return new PiholeReply(response.StatusCode, null);
            }
        }
    }

    /// <summary>
    /// The whole call, body included, within the client's timeout: with <c>ResponseHeadersRead</c>,
    /// <see cref="HttpClient.Timeout"/> stops counting once the headers are in.
    /// </summary>
    private CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        return deadline;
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
