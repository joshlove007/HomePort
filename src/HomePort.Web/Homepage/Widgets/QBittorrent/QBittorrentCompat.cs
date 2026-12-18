using HomePort.Data;
using HomePort.Integrations.QBittorrent;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.QBittorrent;

/// <summary>
/// The Organizr routes for qBittorrent: <c>GET /api/v2/homepage/qbittorrent/queue</c> (docs/spec/api/homepage.md) and
/// <c>POST /api/v2/test/qbittorrent</c> (docs/spec/api/settings.md).
/// </summary>
internal static partial class QBittorrentCompat
{
    public const string NoSessionMessage = "qBittorrent Connect Function - Error: Could not get session ID";

    public const string ResponseErrorMessage = "qBittorrent response error - Check URL and credentials";

    public const string ConnectErrorMessage = "qBittorrent connection error - Check URL";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/qbittorrent/queue", GetQueueAsync).WithWidgetErrors(QBittorrentWidget.TypeId);
        api.MapPost("/test/qbittorrent", TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(QBittorrentWidget.TypeId);
    }

    /// <summary>
    /// The torrents the settings let through, as qBittorrent returned them (less the tracker URL and magnet link, which
    /// carry private trackers' passkeys), in <c>{"content": {"queueItems": [...], "historyItems": false}}</c>.
    /// </summary>
    internal static async Task<IResult> GetQueueAsync(HttpContext http, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "private, no-store";

        // A GET, but it signs in to qBittorrent: a page on another site mustn't make a visitor's browser (which may
        // carry the SameSite=None compat cookie) do that. Scripts and curl send no browser origin headers and pass.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return OrganizrResponse.NotAuthorized();
        }

        var (context, failure) = await HomepageGate.CheckCompatAsync(http, QBittorrentWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        try
        {
            var (settings, queue, changed) = await QBittorrentSource.LoadGatedAsync(context!);
            if (changed is not null)
            {
                return changed.ToCompatResult();
            }

            return queue!.Outcome switch
            {
                QBittorrentOutcome.Ok => OrganizrResponse.Success(new Dictionary<string, object?>
                {
                    ["content"] = new Dictionary<string, object?>
                    {
                        ["queueItems"] = QBittorrentTorrents.Visible(queue.Torrents, settings),
                        ["historyItems"] = false,
                    },
                }),
                QBittorrentOutcome.NoSession => OrganizrResponse.Error(NoSessionMessage, StatusCodes.Status409Conflict),
                _ => OrganizrResponse.Error(ResponseErrorMessage, StatusCodes.Status500InternalServerError),
            };
        }
        catch (Exception exception) when (IsTransport(exception) && !http.RequestAborted.IsCancellationRequested)
        {
            LogUnreachable(loggers.CreateLogger(typeof(QBittorrentCompat)), exception.GetType().Name);
            return OrganizrResponse.Error(ConnectErrorMessage, StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>Signs in with the saved settings (a fresh session, so it really tries) and reads the list.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http, TimeProvider time, ILoggerFactory loggers)
    {
        var services = http.RequestServices;
        var (settings, password) = await QBittorrentSource.ReadSavedAsync(services, http.RequestAborted);
        if (string.IsNullOrWhiteSpace(settings.Url))
        {
            return OrganizrResponse.Error("qBittorrent URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            using var sessions = new QBittorrentSessions(time);
            var queue = await QBittorrentSource.LoadAsync(services, sessions, settings, password, http.RequestAborted);
            return queue.Outcome switch
            {
                QBittorrentOutcome.Ok => OrganizrResponse.Success(message: "API Connection succeeded"),
                QBittorrentOutcome.NoSession => OrganizrResponse.Error(NoSessionMessage, StatusCodes.Status409Conflict),
                _ => OrganizrResponse.Error(ResponseErrorMessage, StatusCodes.Status500InternalServerError),
            };
        }
        catch (Exception exception) when (IsTransport(exception) && !http.RequestAborted.IsCancellationRequested)
        {
            LogUnreachable(loggers.CreateLogger(typeof(QBittorrentCompat)), exception.GetType().Name);
            return OrganizrResponse.Error(ConnectErrorMessage, StatusCodes.Status500InternalServerError);
        }
    }

    internal static bool IsTransport(Exception exception) => exception is HttpRequestException or TaskCanceledException or IOException;

    // The exception text can carry the upstream URL, so only its type is logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "qBittorrent couldn't be reached ({Error}).")]
    private static partial void LogUnreachable(ILogger logger, string error);
}
