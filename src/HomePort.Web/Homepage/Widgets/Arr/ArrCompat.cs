using HomePort.Data;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// The Organizr routes for Sonarr, Radarr and Lidarr (docs/spec/homepage.md rows 9 to 11, docs/spec/api/index.md):
/// <c>GET /api/v2/homepage/&lt;app&gt;/calendar</c>, <c>GET /api/v2/homepage/sonarr|radarr/queue</c> and
/// <c>POST /api/v2/test/&lt;app&gt;</c>. The spec doesn't give their payloads, so the calendar is a list of
/// <see cref="CalendarEvent"/>s and the queue <c>{"content": {"queueItems": [...], "historyItems": false}}</c> of
/// <see cref="ArrQueueItem"/>s, the same shape as qBittorrent's queue, plus <c>totalRecords</c>.
/// </summary>
internal static class ArrCompat
{
    public const string TestSucceeded = "API Connection succeeded";

    public const string NotSetUp = "URL and/or Token not setup";

    public const string NotSetUpCorrectly = "URL and/or Token not setup correctly";

    public static void MapCalendar(RouteGroupBuilder api, ArrApp app)
    {
        api.MapGet($"/homepage/{app.Id}/calendar", Handler(http => CalendarAsync(http, app))).WithWidgetErrors(app.CalendarType);
        api.MapPost($"/test/{app.Id}", Handler(http => TestAsync(http, app)))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(app.CalendarType);
    }

    public static void MapQueue(RouteGroupBuilder api, ArrApp app) =>
        api.MapGet($"/homepage/{app.Id}/queue", Handler(http => QueueAsync(http, app))).WithWidgetErrors(app.QueueType);

    /// <summary>The events of the calendar window (<c>calendarStart</c> days back to <c>calendarEnd</c> days ahead), sorted by start.</summary>
    internal static async Task<IResult> CalendarAsync(HttpContext http, ArrApp app)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.CalendarType);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach the app: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (saved, changed) = await ArrSource.ReadGatedAsync(context!, app);
        if (changed is not null)
        {
            return changed.ToCompatResult();
        }

        var (_, result) = await ArrSource.CalendarAsync(http.RequestServices, app, saved, http.RequestAborted);
        return result.AnyOk ? OrganizrResponse.Success(result.Items) : Failed(app, result.Failure);
    }

    internal static async Task<IResult> QueueAsync(HttpContext http, ArrApp app)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.QueueType);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (saved, changed) = await ArrSource.ReadGatedAsync(context!, app);
        if (changed is not null)
        {
            return changed.ToCompatResult();
        }

        var result = await ArrSource.QueueAsync(http.RequestServices, app, saved, http.RequestAborted);
        return result.AnyOk
            ? OrganizrResponse.Success(new Dictionary<string, object?>
            {
                ["content"] = new Dictionary<string, object?>
                {
                    ["queueItems"] = result.Items,
                    ["historyItems"] = false,
                    // HomePort's own: how many downloads the apps have in all, more than queueItems when it was cut short.
                    ["totalRecords"] = result.Total,
                },
            })
            : Failed(app, result.Failure);
    }

    /// <summary>
    /// Calls every saved server once, uncached, like Plex's test: 200 when every server answered (and there was at least
    /// one), 422 when a server refuses or misanswers or the URL list names no server, 500 when one can't be reached.
    /// </summary>
    internal static async Task<IResult> TestAsync(HttpContext http, ArrApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var saved = await ArrSource.ReadSavedAsync(http.RequestServices, app, http.RequestAborted);
        if (ArrSource.MissingSetting(app, saved.Settings, saved.Token) is not null)
        {
            return OrganizrResponse.Error(NotSetUp, StatusCodes.Status422UnprocessableEntity);
        }

        var result = await ArrSource.TestAsync(http.RequestServices, app, saved.Settings, saved.Token, http.RequestAborted);
        return result.AnyOk && result.Failed == 0 ? OrganizrResponse.Success(message: TestSucceeded)
            : result.Servers.Contains(ArrOutcome.Unreachable) ? OrganizrResponse.Error($"{app.Name} connection error", StatusCodes.Status500InternalServerError)
            : OrganizrResponse.Error(NotSetUpCorrectly, StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>A route handler (not a RequestDelegate, whose result would be dropped) for one app.</summary>
    private static Delegate Handler(Func<HttpContext, Task<IResult>> handle) => handle;

    internal static IResult Failed(ArrApp app, ArrOutcome outcome) => outcome switch
    {
        ArrOutcome.Rejected => OrganizrResponse.Error($"{app.Name} response error - Check API key", StatusCodes.Status409Conflict),
        ArrOutcome.NotConfigured => OrganizrResponse.Error($"{app.TokenKey} was not supplied", StatusCodes.Status422UnprocessableEntity),
        ArrOutcome.BadAnswer => OrganizrResponse.Error($"{app.Name} response error - Check URL", StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error($"{app.Name} connection error - Check URL", StatusCodes.Status500InternalServerError),
    };
}
