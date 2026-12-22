using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Plex;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;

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
        app.MapGet(RecentPath, (Delegate)((HttpContext http) => HomePortAsync(http, PlexBlock.Recent)))
            .WithWidgetErrors(PlexWidget.Type).RequireHomepageHeader();
        app.MapGet(PlaylistsPath, (Delegate)((HttpContext http) => HomePortAsync(http, PlexBlock.Playlists)))
            .WithWidgetErrors(PlexWidget.Type).RequireHomepageHeader();
    }

    public static void MapCompat(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/plex/streams", (Delegate)((HttpContext http) => CompatListAsync(http, PlexBlock.Streams))).WithWidgetErrors(PlexWidget.Type);
        api.MapGet("/homepage/plex/recent", (Delegate)((HttpContext http) => CompatListAsync(http, PlexBlock.Recent))).WithWidgetErrors(PlexWidget.Type);
        api.MapGet("/homepage/plex/playlists", (Delegate)CompatPlaylistsAsync).WithWidgetErrors(PlexWidget.Type);
        api.MapPost("/homepage/plex/metadata", (Delegate)CompatMetadataAsync).WithWidgetErrors(PlexWidget.Type).RequireCompatFormKey();
        api.MapGet("/homepage/plex/search/{query}", (Delegate)CompatSearchAsync).WithWidgetErrors(PlexWidget.Type);
    }

    /// <summary>
    /// The card's data (<c>/homepage/data/plex</c>): now playing, when the caller may see it. Otherwise an empty
    /// <c>{}</c>, which homepage.js takes as a frame around the recently added and playlists regions, carrying no data
    /// of its own, so its success never hides their failures.
    /// </summary>
    public static async Task<object> CardAsync(HomepageWidgetContext context)
    {
        var saved = await PlexSource.ReadSavedAsync(context);
        if (!PlexAccess.Allows(saved.Settings, PlexBlock.Streams, context.CallerGroupId) || !CompatFormKey.IsSameOrigin(context.Http.Request))
        {
            return new { };
        }

        var source = PlexSource.Open(context.Services, saved);
        var view = await source.ViewForAsync(context.Services, context.CallerGroupId, withNames: true, context.Aborted);
        return new { streams = true, items = await source.StreamsAsync(view, context.Aborted), showNames = view.ShowUser };
    }

    /// <summary>A block's data as JSON for the card, with the data route's statuses (401/403/409/422/502).</summary>
    internal static async Task<IResult> HomePortAsync(HttpContext http, PlexBlock block)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Error(StatusCodes.Status403Forbidden, "Cross-site requests aren't allowed.");
        }

        var caller = CurrentUser.From(http);
        var (context, failure) = await HomepageGate.CheckAsync(http, Widget(http), caller.GroupId, Rules(block));
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        try
        {
            var source = PlexSource.Open(http.RequestServices, await PlexSource.ReadSavedAsync(context!));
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
    internal static async Task<IResult> CompatListAsync(HttpContext http, PlexBlock block)
    {
        var (source, view, failure) = await OpenCompatAsync(http, Rules(block), withNames: block == PlexBlock.Streams);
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
    internal static async Task<IResult> CompatPlaylistsAsync(HttpContext http)
    {
        var (source, view, failure) = await OpenCompatAsync(http, Rules(PlexBlock.Playlists));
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
    internal static async Task<IResult> CompatMetadataAsync(HttpContext http)
    {
        var (source, view, failure) = await OpenCompatAsync(http, Rules());
        if (failure is not null)
        {
            return failure;
        }

        if (!PlexAccess.AllowsAny(source!.Settings, CompatCaller.From(http).GroupId))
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

    /// <summary>Longest search query passed to Plex, after trimming.</summary>
    public const int MaxQueryLength = 100;

    /// <summary>
    /// <c>GET /api/v2/homepage/plex/search/{query}</c>: the library items matching the query, as a list like
    /// <c>/plex/metadata</c>'s, through the configured server. Beyond the item gate it needs Organizr's media search
    /// switch and group (<c>mediaSearch</c>, <c>mediaSearchAuth</c>, read as <c>/api/v2/launch</c> reads them for the
    /// search box: 409 when it's off, 401 below its group), then at least one Plex block for the caller (else 401), and
    /// items from libraries excluded from now playing, recently added or search are left out. The query is 1 to
    /// <see cref="MaxQueryLength"/> characters without control characters (else 422) and is never logged.
    /// </summary>
    internal static async Task<IResult> CompatSearchAsync(HttpContext http, string query)
    {
        var (source, view, failure) = await OpenCompatAsync(http, async context => [await MediaSearchRuleAsync(context)]);
        if (failure is not null)
        {
            return failure;
        }

        if (!PlexAccess.AllowsAny(source!.Settings, CompatCaller.From(http).GroupId))
        {
            return OrganizrResponse.Error(HomepageGate.NotApprovedMessage, StatusCodes.Status401Unauthorized);
        }

        query = QueryAsTyped(http, query).Trim();
        if (query.Length == 0)
        {
            return OrganizrResponse.Error("Plex search query is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        if (query.Length > MaxQueryLength || query.Any(char.IsControl))
        {
            return OrganizrResponse.Error("Plex search query is invalid", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var items = await source.SearchAsync(query, view!, http.RequestAborted);
            return OrganizrResponse.Success(CompatData(source, view!, http, JsonSerializer.SerializeToNode(items, JsonSerializerOptions.Web)));
        }
        catch (Exception exception) when (IsUpstreamFailure(exception, http))
        {
            return CompatFailure(http, "Search", exception);
        }
    }

    /// <summary>Organizr's media search switch and its group, the keys the launch settings' search box reads.</summary>
    public const string MediaSearchKey = "mediaSearch";

    public const string MediaSearchAuthKey = "mediaSearchAuth";

    /// <summary>
    /// The search query as it was sent. ASP.NET Core decodes the path but leaves an encoded slash (<c>%2F</c>) in a route
    /// value, so "AC/DC" would reach Plex as "AC%2FDC". The last segment of the request's raw target is decoded exactly
    /// once instead, so a typed "%2F" (sent as <c>%252F</c>) stays "%2F". When that segment isn't the route value (a
    /// path the server tidied up), the route value is used as it is.
    /// </summary>
    internal static string QueryAsTyped(HttpContext http, string routeValue)
    {
        var target = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(target))
        {
            return routeValue;
        }

        var path = target.Split('?', 2)[0].TrimEnd('/');
        var segment = path[(path.LastIndexOf('/') + 1)..];
        // Decoded the server's way (an encoded slash kept), it must be the route value.
        var asRouted = Uri.UnescapeDataString(EncodedSlash().Replace(segment, slash => "%25" + slash.Value[1..]));
        return asRouted == routeValue ? Uri.UnescapeDataString(segment) : routeValue;
    }

    [GeneratedRegex("%2[Ff]")]
    private static partial Regex EncodedSlash();

    /// <summary>
    /// The media search switch and group as a gate rule, read the way <c>/api/v2/launch</c> reads them (the unmapped
    /// bag over Organizr's defaults, off and group 1; a group that isn't a whole number lets nobody in), inside the
    /// request's settings snapshot.
    /// </summary>
    private static async Task<HomepageGateRule> MediaSearchRuleAsync(HomepageWidgetContext context)
    {
        var (on, level) = await ReadMediaSearchAsync(context.Services.GetRequiredService<HomePortDb>(), context.Aborted);
        return new HomepageGateRule(MediaSearchKey, on, level);
    }

    /// <summary>
    /// The media search switch and the highest group id it's for (<see cref="NobodyLevel"/> when the group can't be
    /// read): the card's search box and the settings page show what the search route will do.
    /// </summary>
    internal static async Task<(bool On, int Level)> ReadMediaSearchAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Name == SettingsMap.UnmappedSection, cancellationToken);
        var bag = row is null ? [] : ConfigView.Parse(row.Json);
        var config = new LaunchConfig(
            new Dictionary<string, JsonNode?>
            {
                [MediaSearchKey] = ConfigView.Unmapped(MediaSearchKey, bag),
                [MediaSearchAuthKey] = ConfigView.Unmapped(MediaSearchAuthKey, bag),
            },
            CurrentUser.Guest);
        return (config.Flag(MediaSearchKey), config.Level(MediaSearchAuthKey) ?? NobodyLevel);
    }

    // No caller's group is at or below this.
    internal const int NobodyLevel = -1;

    /// <summary>
    /// The gate rules of <paramref name="blocks"/>, from the request's snapshot (<see cref="PlexSource.ReadSavedAsync(HomepageWidgetContext)"/>),
    /// so the blocks are checked against the same settings the route then loads with.
    /// </summary>
    private static Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> Rules(params PlexBlock[] blocks) => async context =>
    {
        var settings = (await PlexSource.ReadSavedAsync(context)).Settings;
        return [.. blocks.Select(block => PlexAccess.Rule(settings, block))];
    };

    /// <summary>The cross-site check and the gate for a compat route, then the server to call (from the request's snapshot).</summary>
    private static async Task<(PlexSource? Source, PlexView? View, IResult? Failure)> OpenCompatAsync(
        HttpContext http, Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> rules, bool withNames = false)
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
            var source = PlexSource.Open(http.RequestServices, await PlexSource.ReadSavedAsync(context!));
            return (source, await source.ViewForAsync(http.RequestServices, context!.CallerGroupId, withNames, http.RequestAborted), null);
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
        UpstreamReads.Failed(http);
        return exception is HttpRequestException { StatusCode: not null }
            ? OrganizrResponse.Error("Plex API error", StatusCodes.Status401Unauthorized, Array.Empty<object>())
            : OrganizrResponse.Error("Plex connection error", StatusCodes.Status422UnprocessableEntity, UnreachableData);
    }

    /// <summary>Anything but the caller going away counts as Plex failing, so a bad answer never becomes an unhandled 500.</summary>
    internal static bool IsUpstreamFailure(Exception exception, HttpContext http) =>
        exception is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested;


    private static HomepageWidgetInfo Widget(HttpContext http) =>
        http.RequestServices.GetRequiredService<HomepageWidgets>().Find(PlexWidget.Type)!;

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PlexEndpoints));

    [GeneratedRegex(@"\W")]
    private static partial Regex NonWord();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plex homepage data ({Block}) couldn't be loaded ({Error}).")]
    private static partial void LogLoadFailed(ILogger logger, string block, string error);
}
