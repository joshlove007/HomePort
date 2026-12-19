using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.YouTube;

/// <summary>A search hit: the video id, title, channel, publish time and its thumbnail URLs by size.</summary>
public sealed record YouTubeVideo(string VideoId, string Title, string ChannelTitle, string? PublishedAt, IReadOnlyDictionary<string, string> Thumbnails);

/// <summary>What YouTube answered: the status, and the videos when it was a readable 2xx answer.</summary>
public sealed record YouTubeAnswer(HttpStatusCode Status, IReadOnlyList<YouTubeVideo>? Videos);

/// <summary>
/// The YouTube Data API v3 search call, from its public documentation: <c>GET youtube/v3/search?part=snippet&amp;type=video
/// &amp;q=..&amp;key=..</c>. Organizr's Misc settings hold the key, for trailers. The key travels in the query string, so the
/// request URL is never logged.
/// </summary>
public sealed class YouTubeClient(HttpClient http)
{
    /// <summary>The API key, Organizr's <c>youtubeAPI</c>.</summary>
    public const string ApiKeySecret = "homepage.misc.youtubeApiKey";

    public const int MaxResults = 5;

    public const int MaxQueryLength = 200;

    public const int MaxResponseBytes = 512 * 1024;

    public static IntegrationServer Server { get; } = IntegrationServer.Create("https://www.googleapis.com")!;

    private static readonly string[] ThumbnailSizes = ["default", "medium", "high"];

    /// <summary>
    /// Videos matching <paramref name="query"/>. Throws <see cref="HttpRequestException"/> when YouTube can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<YouTubeAnswer> SearchAsync(string apiKey, string query, CancellationToken cancellationToken)
    {
        var path = $"youtube/v3/search?part=snippet&type=video&maxResults={MaxResults}&q={Uri.EscapeDataString(query)}&key={Uri.EscapeDataString(apiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("application/json");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new YouTubeAnswer(answer.Status, answer.Body is null ? null : Parse(answer.Body));
    }

    internal static List<YouTubeVideo>? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var videos = new List<YouTubeVideo>();
            foreach (var item in items.EnumerateArray().Take(MaxResults * 2))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Object ||
                    Text(id, "videoId") is not { } videoId || !item.TryGetProperty("snippet", out var snippet) || snippet.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                videos.Add(new YouTubeVideo(videoId, Text(snippet, "title") ?? string.Empty, Text(snippet, "channelTitle") ?? string.Empty,
                    Text(snippet, "publishedAt"), Thumbnails(snippet)));
            }

            return videos;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> Thumbnails(JsonElement snippet)
    {
        var thumbnails = new Dictionary<string, string>(StringComparer.Ordinal);
        if (snippet.TryGetProperty("thumbnails", out var all) && all.ValueKind == JsonValueKind.Object)
        {
            foreach (var size in ThumbnailSizes)
            {
                if (all.TryGetProperty(size, out var thumbnail) && thumbnail.ValueKind == JsonValueKind.Object &&
                    Text(thumbnail, "url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                {
                    thumbnails[size] = uri.AbsoluteUri;
                }
            }
        }

        return thumbnails;
    }

    private static string? Text(JsonElement element, string name)
    {
        var text = element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
        return string.IsNullOrEmpty(text) ? null : text.Length > 500 ? text[..500] : text;
    }
}
