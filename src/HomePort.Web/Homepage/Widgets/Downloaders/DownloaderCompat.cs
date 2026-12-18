using HomePort.Data;
using HomePort.Integrations.Downloaders;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>
/// The Organizr routes of a download client widget: <c>GET /api/v2/homepage/&lt;type&gt;/queue</c> (item gate) and
/// <c>POST /api/v2/test/&lt;type&gt;</c> (Co-Admin, saved settings), docs/spec/api/index.md. The queue answers like
/// qBittorrent's: <c>{"content": {"queueItems": [...], "historyItems": [...] or false}}</c>, the app's own objects with
/// only the fields HomePort passes on.
/// </summary>
internal static partial class DownloaderCompat
{
    public const string TestSucceeded = "API Connection succeeded";

    public static void Map(RouteGroupBuilder api, DownloaderApp app)
    {
        api.MapGet($"/homepage/{app.Type}/queue", (HttpContext http, ILoggerFactory loggers) => GetQueueAsync(http, app, loggers))
            .WithWidgetErrors(app.Type);
        api.MapPost($"/test/{app.Type}", (HttpContext http, ILoggerFactory loggers) => TestAsync(http, app, loggers))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(app.Type);
    }

    public static string RefusedMessage(DownloaderApp app) => $"{app.Title} response error - Check credentials";

    public static string ResponseErrorMessage(DownloaderApp app) => $"{app.Title} response error - Check URL and credentials";

    public static string ConnectErrorMessage(DownloaderApp app) => $"{app.Title} connection error - Check URL";

    public static string DisconnectedMessage(DownloaderApp app) => $"{app.Title} is not connected to a daemon";

    internal static async Task<IResult> GetQueueAsync(HttpContext http, DownloaderApp app, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Type);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // A GET, but it calls the app: a page on another site mustn't make a visitor's browser (which may carry the
        // SameSite=None compat cookie) do that. Scripts and curl send no browser origin headers and pass.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        return await CallAsync(http, app, loggers, async () =>
        {
            var (settings, queue, changed) = await DownloaderSource.LoadGatedAsync(context!, app);
            if (changed is not null)
            {
                return changed.ToCompatResult();
            }

            if (queue!.Outcome != DownloaderOutcome.Ok)
            {
                return Failure(app, queue.Outcome);
            }

            var (hideSeeding, hideCompleted) = settings is TorrentClientSettings torrent ? (torrent.HideSeeding, torrent.HideCompleted) : (false, false);
            return OrganizrResponse.Success(new Dictionary<string, object?>
            {
                ["content"] = new Dictionary<string, object?>
                {
                    ["queueItems"] = queue.Visible(hideSeeding, hideCompleted).Select(item => item.Upstream).ToList(),
                    ["historyItems"] = queue.History is { } history ? history.Select(item => item.Upstream).ToList() : (object)false,
                },
            });
        });
    }

    /// <summary>Signs in with the saved settings (fresh sessions, so it really tries) and reads the queue.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http, DownloaderApp app, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "no-store";
        var services = http.RequestServices;
        var (settings, secret) = await DownloaderSource.ReadSavedAsync(services, app, http.RequestAborted);
        if (string.IsNullOrWhiteSpace(settings.Url))
        {
            return OrganizrResponse.Error($"{app.Title} URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        return await CallAsync(http, app, loggers, async () =>
        {
            var sessions = new DownloaderSessions(services.GetRequiredService<TimeProvider>());
            var queue = await app.Load(services, sessions, settings, secret, http.RequestAborted);
            return queue.Outcome == DownloaderOutcome.Ok ? OrganizrResponse.Success(message: TestSucceeded) : Failure(app, queue.Outcome);
        });
    }

    /// <summary>Runs a call to the app; one that can't be reached is Organizr's 500 envelope, with only the exception's type logged.</summary>
    internal static async Task<IResult> CallAsync(HttpContext http, DownloaderApp app, ILoggerFactory loggers, Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception exception) when (DownloaderSource.IsTransport(exception) && !http.RequestAborted.IsCancellationRequested)
        {
            LogUnreachable(loggers.CreateLogger(typeof(DownloaderCompat)), app.Title, exception.GetType().Name);
            return OrganizrResponse.Error(ConnectErrorMessage(app), StatusCodes.Status500InternalServerError);
        }
    }

    internal static IResult Failure(DownloaderApp app, DownloaderOutcome outcome) => outcome switch
    {
        DownloaderOutcome.Refused => OrganizrResponse.Error(RefusedMessage(app), StatusCodes.Status409Conflict),
        DownloaderOutcome.Disconnected => OrganizrResponse.Error(DisconnectedMessage(app), StatusCodes.Status409Conflict),
        _ => OrganizrResponse.Error(ResponseErrorMessage(app), StatusCodes.Status500InternalServerError),
    };

    // The exception text can carry the upstream URL (SABnzbd's has the API key in it), so only its type is logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "{App} couldn't be reached ({Error}).")]
    private static partial void LogUnreachable(ILogger logger, string app, string error);
}
