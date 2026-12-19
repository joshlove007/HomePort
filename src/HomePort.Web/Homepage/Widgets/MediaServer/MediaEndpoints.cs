using HomePort.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Integrations.MediaServer;
using HomePort.Web.Auth;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// The Jellyfin and Emby cards' data routes (now playing and recently added refresh separately, on the intervals
/// shared with Plex) and Organizr's <c>/api/v2/homepage/&lt;app&gt;/...</c> routes (docs/spec/homepage.md, rows 15
/// and 16). Every route runs the item gate plus the block's own switch and group. Requests from another site are
/// refused before the server is called, so a page elsewhere can't make a visitor's browser (signed in through the
/// SameSite=None compat cookie) load it.
/// </summary>
internal static partial class MediaEndpoints
{
    public static string StreamsPath(MediaServerApp app) => $"/homepage/{app.Type}/streams";

    public static string RecentPath(MediaServerApp app) => $"/homepage/{app.Type}/recent";

    public static void MapHomePort(IEndpointRouteBuilder routes, MediaServerApp app)
    {
        routes.MapGet(StreamsPath(app), (Delegate)((HttpContext http) => HomePortAsync(http, app, MediaBlock.Streams))).WithWidgetErrors(app.Type).RequireHomepageHeader();
        routes.MapGet(RecentPath(app), (Delegate)((HttpContext http) => HomePortAsync(http, app, MediaBlock.Recent))).WithWidgetErrors(app.Type).RequireHomepageHeader();
    }

    public static void MapCompat(RouteGroupBuilder api, MediaServerApp app)
    {
        api.MapGet($"/homepage/{app.Type}/streams", (Delegate)((HttpContext http) => CompatListAsync(http, app, MediaBlock.Streams))).WithWidgetErrors(app.Type);
        api.MapGet($"/homepage/{app.Type}/recent", (Delegate)((HttpContext http) => CompatListAsync(http, app, MediaBlock.Recent))).WithWidgetErrors(app.Type);
        api.MapPost($"/homepage/{app.Type}/metadata", (Delegate)((HttpContext http) => CompatMetadataAsync(http, app))).WithWidgetErrors(app.Type).RequireCompatFormKey();
    }

    /// <summary>A block's data as JSON for the card, with the data route's statuses (401/403/409/422/502).</summary>
    internal static async Task<IResult> HomePortAsync(HttpContext http, MediaServerApp app, MediaBlock block)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Error(StatusCodes.Status403Forbidden, "Cross-site requests aren't allowed.");
        }

        var caller = CurrentUser.From(http);
        var widget = http.RequestServices.GetRequiredService<HomepageWidgets>().Find(app.Type)!;
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, caller.GroupId, BlockRule(app, block));
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        try
        {
            var source = MediaSource.Open(app, http.RequestServices, await app.SnapshotAsync(context!));
            var view = source.ViewFor(context!.CallerGroupId);
            if (block == MediaBlock.Streams)
            {
                var streams = await source.StreamsAsync(view, http.RequestAborted);
                return Results.Json(new { items = streams, showNames = view.ShowUser, empty = streams.Count == 0 });
            }

            var items = await source.RecentAsync(view, http.RequestAborted);
            return Results.Json(new
            {
                movies = items.Where(item => item.Type == "movie"),
                tv = items.Where(item => item.Type == "tv"),
                music = items.Where(item => item.Type == "music"),
                empty = items.Count == 0,
            });
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            LogLoadFailed(Logger(http), app.Type, block.ToString(), exception.GetType().Name);
            return Error(StatusCodes.Status502BadGateway, $"{app.Title} couldn't be reached.");
        }
    }

    /// <summary>
    /// <c>GET /api/v2/homepage/&lt;app&gt;/streams</c> and <c>/recent</c>: <c>{"content": [item...], "showNames",
    /// "group"}</c>. The server answering non-2xx gives 401 with <c>data: []</c>; not reaching it (or an answer that
    /// can't be read), 422.
    /// </summary>
    internal static async Task<IResult> CompatListAsync(HttpContext http, MediaServerApp app, MediaBlock block)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Type, BlockRule(app, block));
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        try
        {
            var source = MediaSource.Open(app, http.RequestServices, await app.SnapshotAsync(context!));
            var view = source.ViewFor(context!.CallerGroupId);
            var items = block == MediaBlock.Streams
                ? await source.StreamsAsync(view, http.RequestAborted)
                : await source.RecentAsync(view, http.RequestAborted);
            return OrganizrResponse.Success(CompatData(view, http, items));
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            return CompatFailure(http, app, block.ToString(), exception);
        }
    }

    /// <summary>
    /// <c>POST /api/v2/homepage/&lt;app&gt;/metadata</c> with <c>key</c> = an item id: the item as a list of one. Beyond
    /// the item gate the caller must be allowed at least one block (else 401), and an item the library account can't see
    /// comes back as an empty list, so the route can't list what the card hides.
    /// </summary>
    internal static async Task<IResult> CompatMetadataAsync(HttpContext http, MediaServerApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Type);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var saved = await app.SnapshotAsync(context!);
        if (!MediaAccess.AllowsAny(app, saved.Settings, context!.CallerGroupId))
        {
            return OrganizrResponse.Error(HomepageGate.NotApprovedMessage, StatusCodes.Status401Unauthorized);
        }

        var key = (await CompatBody.ReadAsync(http.Request)).Text("key")?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return OrganizrResponse.Error($"{app.Title} Metadata key is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        if (!MediaServerClient.IsItemId(key))
        {
            return OrganizrResponse.Error($"{app.Title} Metadata key is invalid", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var source = MediaSource.Open(app, http.RequestServices, saved);
            var view = source.ViewFor(context.CallerGroupId);
            return OrganizrResponse.Success(CompatData(view, http, await source.MetadataAsync(key, view, http.RequestAborted)));
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            return CompatFailure(http, app, "Metadata", exception);
        }
    }

    /// <summary>
    /// The block's own switch and group as a gate rule, from the request's snapshot (<see cref="MediaServerApp.SnapshotAsync"/>):
    /// the gate checks, and the route then loads with, the same settings and connection.
    /// </summary>
    private static Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> BlockRule(MediaServerApp app, MediaBlock block) =>
        async context => [MediaAccess.Rule(app, (await app.SnapshotAsync(context)).Settings, block)];

    private static JsonObject CompatData(MediaView view, HttpContext http, IReadOnlyList<MediaItem> items) => new()
    {
        ["content"] = JsonSerializer.SerializeToNode(items, JsonSerializerOptions.Web),
        ["showNames"] = view.ShowUser,
        ["group"] = CompatCaller.From(http).GroupId.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>The server answered non-2xx: 401 with <c>data: []</c>. Couldn't reach or read it: 422. Never the exception text.</summary>
    private static IResult CompatFailure(HttpContext http, MediaServerApp app, string what, Exception exception)
    {
        LogLoadFailed(Logger(http), app.Type, what, exception.GetType().Name);
        UpstreamReads.Failed(http);
        return exception is HttpRequestException { StatusCode: not null }
            ? OrganizrResponse.Error($"{app.Title} API error", StatusCodes.Status401Unauthorized, Array.Empty<object>())
            : OrganizrResponse.Error($"{app.Title} connection error", StatusCodes.Status422UnprocessableEntity, new[] { $"{app.Title} couldn't be reached." });
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MediaEndpoints));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Homepage data from {Type} ({Block}) couldn't be loaded ({Error}).")]
    private static partial void LogLoadFailed(ILogger logger, string type, string block, string error);
}
