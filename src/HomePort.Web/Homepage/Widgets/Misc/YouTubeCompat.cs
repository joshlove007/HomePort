using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.YouTube;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// <c>GET /api/v2/homepage/youtube/{query}</c> (docs/spec/api/index.md, "YouTube search (trailers)"), with the key from
/// Organizr's Misc settings (<c>youtubeAPI</c>). Organizr leaves it open to anyone; HomePort asks for a signed-in caller on
/// its own pages, since every call spends the admin's YouTube quota. The data keeps YouTube's own shape for the fields it
/// passes on: <c>{"items": [{"id": {"kind", "videoId"}, "snippet": {"title", "channelTitle", "publishedAt",
/// "thumbnails": {"default": {"url"}, ...}}}]}</c>, so a client reading <c>items[0].id.videoId</c> works.
/// </summary>
internal static partial class YouTubeCompat
{
    public const string ClientName = "youtube";

    public const string MissingKey = "youtubeAPI was not supplied";

    public const string ConnectionError = "YouTube connection error";

    public const string BadQuery = "YouTube search query is not valid";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/youtube/{query}", SearchAsync).RequireCompatGroup(GroupLevels.AnySignedIn);

    internal static async Task<IResult> SearchAsync(string query, HttpContext http, SecretStore secrets, IntegrationClients clients, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        if (await secrets.GetAsync(YouTubeClient.ApiKeySecret, http.RequestAborted) is not { Length: > 0 } key)
        {
            return OrganizrResponse.Error(MissingKey, StatusCodes.Status422UnprocessableEntity);
        }

        var text = query.Trim();
        if (text.Length is 0 or > YouTubeClient.MaxQueryLength)
        {
            return OrganizrResponse.Error(BadQuery, StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var answer = await clients.Create<YouTubeClient>(ClientName, YouTubeClient.Server).SearchAsync(key, text, http.RequestAborted);
            return answer.Videos is { } videos
                ? OrganizrResponse.Success(new { items = videos.Select(Item).ToList() })
                : OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict);
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            // The request URL holds the key; only the exception's type is logged.
            LogFailed(loggers.CreateLogger(typeof(YouTubeCompat)), exception.GetType().Name);
            return OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError);
        }
    }

    private static object Item(YouTubeVideo video) => new
    {
        id = new { kind = "youtube#video", videoId = video.VideoId },
        snippet = new
        {
            title = video.Title,
            channelTitle = video.ChannelTitle,
            publishedAt = video.PublishedAt,
            thumbnails = video.Thumbnails.ToDictionary(thumbnail => thumbnail.Key, thumbnail => new { url = thumbnail.Value }),
        },
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "YouTube search failed ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
