using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.YouTube;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.SelfService;

namespace HomePort.Web.Homepage.Widgets.Misc;

/// <summary>
/// <c>GET /api/v2/homepage/youtube/{query}</c> (docs/spec/api/index.md, "YouTube search (trailers)"), with the key from
/// Organizr's Misc settings (<c>youtubeAPI</c>). Organizr leaves it open to anyone; HomePort asks for a signed-in caller on
/// its own pages, since every call spends the admin's YouTube quota, caches answers by query for an hour and limits searches
/// per person (a minute and a day) and overall (a day, set on the YouTube admin page), answering 429 past them. The data keeps YouTube's own shape for the fields it
/// passes on: <c>{"items": [{"id": {"kind", "videoId"}, "snippet": {"title", "channelTitle", "publishedAt",
/// "thumbnails": {"default": {"url"}, ...}}}]}</c>, so a client reading <c>items[0].id.videoId</c> works.
/// </summary>
internal static partial class YouTubeCompat
{
    public const string ClientName = "youtube";

    public const string MissingKey = "youtubeAPI was not supplied";

    public const string ConnectionError = "YouTube connection error";

    public const string BadQuery = "YouTube search query is not valid";

    public const string TooMany = "Too many YouTube searches. Try again later.";

    // YouTube's free quota is about a hundred searches a day: a person may search a few times a minute and 20 times a
    // day, and everyone together YouTubeSettings.DailySearches times a day.
    public const int PerPersonPerMinute = 5;

    public const int PerPersonPerDay = 20;

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/youtube/{query}", SearchAsync).RequireCompatGroup(GroupLevels.AnySignedIn);

    internal static async Task<IResult> SearchAsync(
        string query, HttpContext http, SecretStore secrets, SettingsStore settings, IntegrationClients clients, YouTubeSearchCache cache, RequestLimits limits,
        YouTubeQuota quota, ILoggerFactory loggers)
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

        // Only searches that reach YouTube count; the per-person limit goes first, so one person can't use up everyone's.
        // It runs inside the shared search, only for the one that would make the call (YouTubeSearchCache.Search).
        var caller = CurrentUser.From(http).Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "api";
        var daily = (await settings.GetAsync<YouTubeSettings>(YouTubeSettings.Section, http.RequestAborted)).EffectiveDailySearches;
        bool Admit() => limits.TryHit("youtube-user:" + caller, PerPersonPerMinute, TimeSpan.FromMinutes(1)) && quota.TryHit(caller, PerPersonPerDay, daily);

        // A shared search that someone else's limit refused is tried again as this caller's own, at most twice.
        for (var attempt = 0; ; attempt++)
        {
            if (cache.Find(text) is { } cached)
            {
                return Success(cached);
            }

            // The call belongs to no one caller, so whoever started it leaving doesn't cancel it for the others; the
            // client's own timeout ends it.
            var search = cache.Search(text, Admit, () => clients.Create<YouTubeClient>(ClientName, YouTubeClient.Server).SearchAsync(key, text, CancellationToken.None),
                out var joined);
            YouTubeSearch result;
            try
            {
                result = await search.WaitAsync(http.RequestAborted);
            }
            catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
            {
                // The request URL holds the key; only the exception's type is logged.
                LogFailed(loggers.CreateLogger(typeof(YouTubeCompat)), exception.GetType().Name);
                return OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError);
            }

            if (result.Limited && joined && attempt < 2)
            {
                continue;
            }

            return result.Videos is { } videos ? Success(videos)
                : result.Limited ? OrganizrResponse.Error(TooMany, StatusCodes.Status429TooManyRequests)
                : OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict);
        }
    }
    private static IResult Success(IReadOnlyList<YouTubeVideo> videos) => OrganizrResponse.Success(new { items = videos.Select(Item).ToList() });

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
