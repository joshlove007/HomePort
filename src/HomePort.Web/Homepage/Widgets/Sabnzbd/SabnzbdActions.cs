using HomePort.Data;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Sabnzbd;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Sabnzbd;

/// <summary>
/// Pausing and resuming SABnzbd's whole queue. Organizr's routes, <c>POST /api/v2/homepage/sabnzbd/queue/pause</c> and
/// <c>.../resume</c>, need level 1 and the item gate (docs/spec/api/index.md); the card's buttons use HomePort's own
/// <c>POST /homepage/sabnzbd/queue/{pause|resume}</c> with the same rules. Both only take requests from HomePort's own
/// pages (or scripts), never from another site, and each change is in the audit log.
/// </summary>
internal static partial class SabnzbdActions
{
    public static void MapCompat(RouteGroupBuilder api)
    {
        api.MapPost("/homepage/sabnzbd/queue/pause", (HttpContext http, ILoggerFactory loggers) => CompatAsync(http, pause: true, loggers))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(SabnzbdWidget.TypeId);
        api.MapPost("/homepage/sabnzbd/queue/resume", (HttpContext http, ILoggerFactory loggers) => CompatAsync(http, pause: false, loggers))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(SabnzbdWidget.TypeId);
    }

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapPost("/homepage/sabnzbd/queue/{action}", NativeAsync).RequireHomepageHeader().WithWidgetErrors(SabnzbdWidget.TypeId);

    private static async Task<IResult> CompatAsync(HttpContext http, bool pause, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (_, failure) = await HomepageGate.CheckCompatAsync(http, SabnzbdWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        return await DownloaderCompat.CallAsync(http, SabnzbdWidget.App, loggers, async () =>
        {
            var outcome = await SetPausedAsync(http, CompatCaller.From(http), pause);
            return outcome == DownloaderOutcome.Ok
                ? OrganizrResponse.Success(message: pause ? "SABnzbd queue paused" : "SABnzbd queue resumed")
                : DownloaderCompat.Failure(SabnzbdWidget.App, outcome);
        });
    }

    /// <summary>The card's buttons: <c>{"paused": true|false}</c>, or <c>{"error": "..."}</c> with the gate's status or 502.</summary>
    internal static async Task<IResult> NativeAsync(string action, HttpContext http, HomepageWidgets widgets, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (action is not ("pause" or "resume"))
        {
            return Error(StatusCodes.Status404NotFound, "No such action.");
        }

        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Error(StatusCodes.Status403Forbidden, "Pause and resume the queue from HomePort's own pages.");
        }

        var caller = CurrentUser.From(http);
        var (_, failure) = await HomepageGate.CheckAsync(http, widgets.Find(SabnzbdWidget.TypeId)!, caller.GroupId);
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        if (!caller.Meets(GroupLevels.CoAdmin))
        {
            return Error(StatusCodes.Status403Forbidden, "Only admins and co-admins can pause and resume the queue.");
        }

        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return Error(gone.Status, SaveCheck.PageMessage);
        }

        var pause = action == "pause";
        try
        {
            return await SetPausedAsync(http, caller, pause) switch
            {
                DownloaderOutcome.Ok => Results.Json(new { paused = pause }),
                DownloaderOutcome.Refused => Error(StatusCodes.Status502BadGateway, "SABnzbd didn't accept the API key."),
                _ => Error(StatusCodes.Status502BadGateway, $"SABnzbd didn't {action} the queue."),
            };
        }
        catch (Exception exception) when (DownloaderSource.IsTransport(exception) && !http.RequestAborted.IsCancellationRequested)
        {
            LogUnreachable(loggers.CreateLogger(typeof(SabnzbdActions)), exception.GetType().Name);
            return Error(StatusCodes.Status502BadGateway, "SABnzbd couldn't be reached.");
        }
    }

    /// <summary>Asks SABnzbd with the saved settings and records a change that worked.</summary>
    private static async Task<DownloaderOutcome> SetPausedAsync(HttpContext http, CurrentUser caller, bool pause)
    {
        var services = http.RequestServices;
        var (settings, apiKey) = await DownloaderSource.ReadSavedAsync(services, SabnzbdWidget.App, http.RequestAborted);
        var client = DownloaderSource.Client<SabnzbdClient>(services, SabnzbdWidget.TypeId, settings);
        var outcome = await client.SetPausedAsync(pause, SabnzbdSettings.FirstEntry(apiKey), http.RequestAborted);
        if (outcome == DownloaderOutcome.Ok)
        {
            var db = services.GetRequiredService<HomePortDb>();
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), pause ? "homepage.pause" : "homepage.resume", "SABnzbd queue");
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return outcome;
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    // The exception text can carry the request URL with the API key in it, so only its type is logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "SABnzbd couldn't be reached ({Error}).")]
    private static partial void LogUnreachable(ILogger logger, string error);
}
