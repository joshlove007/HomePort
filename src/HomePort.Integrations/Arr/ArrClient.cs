using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomePort.Integrations.Arr;

/// <summary>Which of the *arr apps a client talks to; they share one API design but differ in version and names.</summary>
public enum ArrKind
{
    /// <summary>Sonarr v3 and later: episodes, <c>/api/v3</c>.</summary>
    Sonarr,

    /// <summary>Radarr v3 and later: movies, <c>/api/v3</c>.</summary>
    Radarr,

    /// <summary>Lidarr: albums, <c>/api/v1</c>.</summary>
    Lidarr,
}

/// <summary>What an *arr app answered: its status and, for a readable 2xx JSON answer, the body.</summary>
public sealed record ArrReply(HttpStatusCode Status, JsonElement? Body)
{
    /// <summary>401 or 403: the API key was refused.</summary>
    public bool IsRejected => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

/// <summary>
/// Sonarr, Radarr and Lidarr's REST API, from their public API documentation: <c>GET calendar</c> (with <c>start</c>,
/// <c>end</c> and <c>unmonitored</c>), <c>GET queue</c> (paged, with the series, movie or artist included) and
/// <c>GET rootfolder</c> as a connection test. The API key goes in the <c>X-Api-Key</c> header, never in the URL, so it
/// can't end up in a log line or an exception message. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class ArrClient(HttpClient http)
{
    /// <summary>The largest answer read; a calendar with the series included is a few MB at most.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The most queue records one call asks for: all HomePort keeps, in one page. The answer's <c>totalRecords</c> says
    /// how many there are in all.
    /// </summary>
    public const int QueuePageSize = 500;

    /// <summary>
    /// Lidarr's page: the names shown need the artist and album embedded, and an album carries its releases and media,
    /// so 500 of them could pass <see cref="MaxResponseBytes"/>. 100 stays well within it.
    /// </summary>
    public const int LidarrQueuePageSize = 100;

    /// <summary>How many queue records one call asks <paramref name="kind"/> for.</summary>
    public static int QueuePageSizeFor(ArrKind kind) => kind == ArrKind.Lidarr ? LidarrQueuePageSize : QueuePageSize;

    public Task<ArrReply> GetCalendarAsync(ArrKind kind, string apiKey, DateTimeOffset start, DateTimeOffset end, bool? unmonitored, CancellationToken cancellationToken)
    {
        var query = $"calendar?start={Instant(start)}&end={Instant(end)}";
        if (unmonitored is { } include)
        {
            query += $"&unmonitored={(include ? "true" : "false")}";
        }

        query += kind switch
        {
            ArrKind.Sonarr => "&includeSeries=true",
            ArrKind.Lidarr => "&includeArtist=true",
            _ => string.Empty,
        };
        return GetJsonAsync(ApiBase(kind) + query, apiKey, cancellationToken);
    }

    /// <summary>
    /// The queue's first page. Only the objects whose names the card shows are embedded: the series and episode, the
    /// movie, the artist and album. Lidarr asks for a smaller page (<see cref="LidarrQueuePageSize"/>).
    /// </summary>
    public Task<ArrReply> GetQueueAsync(ArrKind kind, string apiKey, CancellationToken cancellationToken)
    {
        var include = kind switch
        {
            ArrKind.Sonarr => "&includeSeries=true&includeEpisode=true",
            ArrKind.Radarr => "&includeMovie=true",
            _ => "&includeArtist=true&includeAlbum=true",
        };
        return GetJsonAsync($"{ApiBase(kind)}queue?page=1&pageSize={QueuePageSizeFor(kind)}{include}", apiKey, cancellationToken);
    }

    /// <summary>The connection test: a cheap authenticated call.</summary>
    public Task<ArrReply> GetRootFoldersAsync(ArrKind kind, string apiKey, CancellationToken cancellationToken) =>
        GetJsonAsync(ApiBase(kind) + "rootfolder", apiKey, cancellationToken);

    /// <summary>An API key that can go in a header: printable ASCII, no spaces.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 512 && apiKey.All(c => c is > ' ' and < (char)127);

    /// <summary>
    /// Sends the call and reads the JSON answer. The whole call, body included, must finish within the client's
    /// timeout. A non-2xx answer has no body; so has a 2xx one that is too big, not JSON or can't be decoded. Transport
    /// problems and timeouts throw (<see cref="HttpRequestException"/>, <see cref="OperationCanceledException"/>).
    /// </summary>
    private async Task<ArrReply> GetJsonAsync(string pathAndQuery, string apiKey, CancellationToken cancellationToken)
    {
        if (!IsUsableKey(apiKey))
        {
            // Never sent: a header value with control characters would be refused anyway.
            return new ArrReply(HttpStatusCode.Unauthorized, null);
        }

        // HttpClient.Timeout stops at the headers with ResponseHeadersRead; this also covers the body, so an app that
        // sends headers and then stalls can't hold the call open.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pathAndQuery, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return new ArrReply(response.StatusCode, null);
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = await ReadAtMostAsync(stream, MaxResponseBytes, timeout.Token);
            if (bytes is null)
            {
                return new ArrReply(response.StatusCode, null);
            }

            using var document = JsonDocument.Parse(bytes);
            return new ArrReply(response.StatusCode, document.RootElement.Clone());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Not JSON, a body that doesn't decode (corrupt gzip or brotli throw different exceptions per runtime) or
            // a dropped connection: nothing readable.
            return new ArrReply(response.StatusCode, null);
        }
    }

    private static string ApiBase(ArrKind kind) => kind == ArrKind.Lidarr ? "api/v1/" : "api/v3/";

    private static string Instant(DateTimeOffset value) =>
        Uri.EscapeDataString(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private static async Task<byte[]?> ReadAtMostAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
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
