using System.Net;

namespace HomePort.Integrations;

/// <summary>What an app answered: its status and, for a 2xx answer that fit the size limit and could be read, the body.</summary>
public sealed record CappedAnswer(HttpStatusCode Status, byte[]? Body)
{
    public bool IsSuccess => (int)Status is >= 200 and <= 299;
}

/// <summary>
/// Sends a request and reads at most a given number of body bytes, all within the client's timeout. With
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/> <see cref="HttpClient.Timeout"/> stops at the headers, so a
/// linked token covers the body too: an app that sends headers and then stalls can't hold the call open.
/// </summary>
public static class CappedResponse
{
    /// <summary>
    /// The answer to <paramref name="request"/>. A body that is too big, can't be decoded (corrupt gzip or brotli throws
    /// different exceptions per encoding and runtime) or breaks off is no body. Not reaching the app throws
    /// <see cref="HttpRequestException"/>; running out of time throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<CappedAnswer> SendAsync(HttpClient http, HttpRequestMessage request, int maxBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return new CappedAnswer(response.StatusCode, response.IsSuccessStatusCode ? await ReadBodyAsync(response, maxBytes, timeout.Token) : null);
    }

    /// <summary>
    /// At most <paramref name="maxBytes"/> of a response sent with <see cref="HttpCompletionOption.ResponseHeadersRead"/>;
    /// null when it's bigger, can't be decoded or breaks off. Give it a token that ends with the call's timeout.
    /// </summary>
    public static async Task<byte[]?> ReadBodyAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await ReadAtMostAsync(stream, maxBytes, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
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
