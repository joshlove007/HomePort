using System.Net.Http.Headers;

namespace HomePort.Integrations.EmbyLiveTv;

/// <summary>
/// Emby's Live TV API, from its public REST documentation (dev.emby.media): <c>GET LiveTv/Info</c> (is Live TV set up),
/// <c>GET LiveTv/Recordings</c>, <c>GET LiveTv/Timers</c> (scheduled recordings) and <c>GET LiveTv/SeriesTimers</c>
/// (series recordings), each answering <c>{"Items": [...], "TotalRecordCount": n}</c>. Paths are relative to the Emby
/// URL, as the Emby widget's are (Emby answers with and without its <c>/emby</c> prefix). The API key goes in the
/// <c>X-Emby-Token</c> header, never in the URL.
/// </summary>
public sealed class EmbyLiveTvClient(HttpClient http)
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>The most recordings asked for: enough for those in progress and the latest finished ones.</summary>
    public const int RecordingsLimit = 100;

    public Task<JsonAnswer> GetInfoAsync(string apiKey, CancellationToken cancellationToken) => GetAsync("LiveTv/Info", apiKey, cancellationToken);

    public Task<JsonAnswer> GetRecordingsAsync(string apiKey, CancellationToken cancellationToken) =>
        GetAsync($"LiveTv/Recordings?Limit={RecordingsLimit}&SortBy=StartDate&SortOrder=Descending", apiKey, cancellationToken);

    public Task<JsonAnswer> GetTimersAsync(string apiKey, CancellationToken cancellationToken) => GetAsync("LiveTv/Timers", apiKey, cancellationToken);

    public Task<JsonAnswer> GetSeriesTimersAsync(string apiKey, CancellationToken cancellationToken) => GetAsync("LiveTv/SeriesTimers", apiKey, cancellationToken);

    /// <summary>An API key that can go in a header: printable ASCII, no spaces.</summary>
    public static bool IsUsableKey(string? apiKey) =>
        !string.IsNullOrEmpty(apiKey) && apiKey.Length <= 512 && apiKey.All(c => c is > ' ' and < (char)127);

    private async Task<JsonAnswer> GetAsync(string path, string apiKey, CancellationToken cancellationToken)
    {
        if (!IsUsableKey(apiKey))
        {
            return new JsonAnswer(System.Net.HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Emby-Token", apiKey);
        return await CappedJson.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }
}
