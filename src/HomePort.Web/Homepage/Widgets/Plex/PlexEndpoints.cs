using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations.Plex;
using HomePort.Web.Auth;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>
/// The Plex card's own data routes (recently added and playlists refresh separately from the card, which loads now
/// playing) and Organizr's <c>/api/v2/homepage/plex/...</c> routes (docs/spec/api/homepage.md). Every route runs the
/// item gate plus the block's own switch and group. Requests from another site are refused before Plex is called, so a
/// page elsewhere can't make a visitor's browser (signed in through the SameSite=None compat cookie) load the server.
/// </summary>
internal static partial class PlexEndpoints
{
    public const string RecentPath = "/homepage/plex/recent";

    public const string PlaylistsPath = "/homepage/plex/playlists";

    private static readonly string[] UnreachableData = ["Plex couldn't be reached."];

    public static void MapHomePort(IEndpointRouteBuilder app)
    {
        app.MapGet(RecentPath, (HttpContext http, SettingsStore settings) => HomePortAsync(http, settings, PlexBlock.Recent))
            .WithWidgetErrors(PlexWidget.Type).RequireHomepageHeader();
        app.MapGet(PlaylistsPath, (HttpContext http, SettingsStore settings) => HomePortAsync(http, settings, PlexBlock.Playlists))
            .WithWidgetErrors(PlexWidget.Type).RequireHomepageHeader();
    }

    public static void MapCompat(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/plex/streams", (HttpContext http, SettingsStore settings) => CompatListAsync(http, settings, PlexBlock.Streams)).WithWidgetErrors(PlexWidget.Type);
        api.MapGet("/homepage/plex/recent", (HttpContext http, SettingsStore settings) => CompatListAsync(http, settings, PlexBlock.Recent)).WithWidgetErrors(PlexWidget.Type);
        api.MapGet("/homepage/plex/playlists", CompatPlaylistsAsync).WithWidgetErrors(PlexWidget.Type);
        api.MapPost("/homepage/plex/metadata", CompatMetadataAsync).WithWidgetErrors(PlexWidget.Type).RequireCompatFormKey();
    }

    /// <summary>The card's data (<c>/homepage/data/plex</c>): now playing, when the caller may see it.</summary>
    public static async Task<object> CardAsync(HomepageWidgetContext context)
    {
        var settings = await context.GetSettingsAsync<PlexSettings>();
        if (!PlexAccess.Allows(settings, PlexBlock.Streams, context.CallerGroupId) || !CompatFormKey.IsSameOrigin(context.Http.Request))
        {
            return new { streams = false, items = Array.Empty<PlexItem>(), showNames = false };
        }

        var source = await PlexSource.OpenAsync(context.Services, settings, settings.StreamRefreshMs, context.Aborted);
        var view = source.ViewFor(context.CallerGroupId, context.Services.GetRequiredService<TimeProvider>());
        return new { streams = true, items = await source.StreamsAsync(view, context.Aborted), showNames = view.ShowUser };
    }

    /// <summary>A block's data as JSON for the card, with the data route's statuses (401/403/409/422/502).</summary>
    internal static async Task<IResult> HomePortAsync(HttpContext http, SettingsStore store, PlexBlock block)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Error(StatusCodes.Status403Forbidden, "Cross-site requests aren't allowed.");
        }

        var caller = CurrentUser.From(http);
        var settings = await ReadSettingsAsync(store, http);
        var (context, failure) = await HomepageGate.CheckAsync(http, Widget(http), caller.GroupId, [PlexAccess.Rule(settings, block)]);
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        try
        {
            var refreshMs = block == PlexBlock.Recent ? settings.RecentRefreshMs : 0;
            var source = await PlexSource.OpenAsync(http.RequestServices, settings, refreshMs, http.RequestAborted);
            var view = source.ViewFor(context!.CallerGroupId, http.RequestServices.GetRequiredService<TimeProvider>());
            if (block == PlexBlock.Recent)
            {
                var items = await source.RecentAsync(view, http.RequestAborted);
                return Results.Json(new
                {
                    movies = items.Where(item => item.Type == "movie"),
                    tv = items.Where(item => item.Type == "tv"),
                    music = items.Where(item => item.Type == "music"),
                    empty = items.Count == 0,
                });
            }

            var playlists = await source.PlaylistsAsync(view, http.RequestAborted);
            return Results.Json(new { playlists = playlists.Select(playlist => new { title = playlist.Title, items = playlist.Items }), empty = playlists.Count == 0 });
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, http))
        {
            LogLoadFailed(Logger(http), block.ToString(), exception.GetType().Name);
            return Error(StatusCodes.Status502BadGateway, "Plex couldn't be reached.");
        }
    }

    /// <summary>
    /// <c>GET /api/v2/homepage/plex/streams</c> and <c>/recent</c>: <c>{"content": [PlexItem...], "plexID", "showNames",
    /// "group"}</c>. Plex answering non-2xx gives 401 with <c>data: []</c>; not reaching it, 422.
    /// </summary>
    internal static async Task<IResult> CompatListAsync(HttpContext http, SettingsStore store, PlexBlock block)
    {
        var settings = await ReadSettingsAsync(store, http);
        var (source, view, failure) = await OpenCompatAsync(http, settings, [PlexAccess.Rule(settings, block)], block == PlexBlock.Streams ? settings.StreamRefreshMs : settings.RecentRefreshMs);
        if (failure is not null)
        {
            return failure;
        }

        try
        {
            var items = block == PlexBlock.Streams
                ? await source!.StreamsAsync(view!, http.RequestAborted)
                : await source!.RecentAsync(view!, http.RequestAborted);
            return OrganizrResponse.Success(CompatData(source, view!, http, JsonSerializer.SerializeToNode(items, JsonSerializerOptions.Web)));
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, http))
        {
            return CompatFailure(http, block.ToString(), exception);
        }
    }

    /// <summary>
    /// <c>GET /api/v2/homepage/plex/playlists</c>: <c>content</c> is an object keyed by each title without its non-word
    /// characters, holding <c>title</c> and the items under <c>"0"</c>, <c>"1"</c>... Any Plex failure is a 500.
    /// </summary>
    internal static async Task<IResult> CompatPlaylistsAsync(HttpContext http, SettingsStore store)
    {
        var settings = await ReadSettingsAsync(store, http);
        var (source, view, failure) = await OpenCompatAsync(http, settings, [PlexAccess.Rule(settings, PlexBlock.Playlists)], 0);
        if (failure is not null)
        {
            return failure;
        }

        try
        {
            var content = new JsonObject();
            foreach (var (title, items) in await source!.PlaylistsAsync(view!, http.RequestAborted))
            {
                var name = NonWord().Replace(title, string.Empty);
                if (content.ContainsKey(name))
                {
                    continue;
                }

                var playlist = new JsonObject { ["title"] = title };
                for (var index = 0; index < items.Count; index++)
                {
                    playlist[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = JsonSerializer.SerializeToNode(items[index], JsonSerializerOptions.Web);
                }

                content[name] = playlist;
            }

            return OrganizrResponse.Success(CompatData(source, view!, http, content));
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, http))
        {
            LogLoadFailed(Logger(http), nameof(PlexBlock.Playlists), exception.GetType().Name);
            return OrganizrResponse.Error("Plex API error", StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// <c>POST /api/v2/homepage/plex/metadata</c> with <c>key</c> = a rating key: the item as a list of one. Beyond the
    /// item gate, the caller must be allowed at least one block (else 401), and items from libraries excluded from now
    /// playing or recently added come back as an empty list, so the route can't list what the card hides.
    /// </summary>
    internal static async Task<IResult> CompatMetadataAsync(HttpContext http, SettingsStore store)
    {
        var settings = await ReadSettingsAsync(store, http);
        var (source, view, failure) = await OpenCompatAsync(http, settings, [], 0);
        if (failure is not null)
        {
            return failure;
        }

        if (!PlexAccess.AllowsAny(settings, CompatCaller.From(http).GroupId))
        {
            return OrganizrResponse.Error(HomepageGate.NotApprovedMessage, StatusCodes.Status401Unauthorized);
        }

        var key = (await CompatBody.ReadAsync(http.Request)).Text("key")?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return OrganizrResponse.Error("Plex Metadata key is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        if (!PlexClient.IsRatingKey(key))
        {
            return OrganizrResponse.Error("Plex Metadata key is invalid", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var items = await source!.MetadataAsync(key, view!, http.RequestAborted);
            return OrganizrResponse.Success(CompatData(source, view!, http, JsonSerializer.SerializeToNode(items, JsonSerializerOptions.Web)));
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, http))
        {
            return CompatFailure(http, "Metadata", exception);
        }
    }

    /// <summary>The cross-site check and the gate for a compat route, then the server to call.</summary>
    private static async Task<(PlexSource? Source, PlexView? View, IResult? Failure)> OpenCompatAsync(
        HttpContext http, PlexSettings settings, HomepageGateRule[] rules, int refreshMs)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(http.Request.Method) && !CompatFormKey.IsSameOrigin(http.Request))
        {
            return (null, null, OrganizrResponse.Error($"Not authorized for current Route: {http.Request.PathBase}{http.Request.Path}", StatusCodes.Status401Unauthorized));
        }

        var (context, failure) = await HomepageGate.CheckCompatAsync(http, PlexWidget.Type, rules);
        if (failure is not null)
        {
            return (null, null, failure.ToCompatResult());
        }

        try
        {
            var source = await PlexSource.OpenAsync(http.RequestServices, settings, refreshMs, http.RequestAborted);
            return (source, source.ViewFor(context!.CallerGroupId, http.RequestServices.GetRequiredService<TimeProvider>()), null);
        }
        catch (HttpRequestException exception)
        {
            return (null, null, CompatFailure(http, "Setup", exception));
        }
    }

    private static JsonObject CompatData(PlexSource source, PlexView view, HttpContext http, JsonNode? content) => new()
    {
        ["content"] = content,
        ["plexID"] = source.MachineId,
        ["showNames"] = view.ShowUser,
        ["group"] = CompatCaller.From(http).GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Plex answered non-2xx: 401 with <c>data: []</c>. Couldn't reach it: 422. Never the exception text, which can hold the URL.</summary>
    private static IResult CompatFailure(HttpContext http, string what, Exception exception)
    {
        LogLoadFailed(Logger(http), what, exception.GetType().Name);
        return exception is HttpRequestException { StatusCode: not null }
            ? OrganizrResponse.Error("Plex API error", StatusCodes.Status401Unauthorized, Array.Empty<object>())
            : OrganizrResponse.Error("Plex connection error", StatusCodes.Status422UnprocessableEntity, UnreachableData);
    }

    /// <summary>Anything but the caller going away counts as Plex failing, so a bad answer never becomes an unhandled 500.</summary>
    internal static bool IsUpstreamFailure(Exception exception, HttpContext http) =>
        exception is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested;

    private static Task<PlexSettings> ReadSettingsAsync(SettingsStore store, HttpContext http) =>
        store.GetAsync<PlexSettings>(PlexSettings.Section, http.RequestAborted);

    private static HomepageWidgetInfo Widget(HttpContext http) =>
        http.RequestServices.GetRequiredService<HomepageWidgets>().Find(PlexWidget.Type)!;

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PlexEndpoints));

    [GeneratedRegex(@"\W")]
    private static partial Regex NonWord();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plex homepage data ({Block}) couldn't be loaded ({Error}).")]
    private static partial void LogLoadFailed(ILogger logger, string block, string error);
}
