using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Emby;
using HomePort.Web.Homepage.Widgets.Jellyfin;
using HomePort.Web.Homepage.Widgets.MediaServer;
using HomePort.Web.Homepage.Widgets.Plex;
using HomePort.Web.Tabs;

namespace HomePort.Web.Compat;

/// <summary>
/// The connection tests of docs/spec/api/settings.md and index.md that no widget maps itself: <c>POST /test/plex</c>,
/// <c>/test/emby</c> and <c>/test/jellyfin</c> (the settings pages' tests with the saved settings and key), the frame
/// check <c>POST /test/iframe</c>, and <c>POST /test/slack-logs</c>, which HomePort doesn't support.
/// </summary>
internal static class TestCompatEndpoints
{
    public const string Succeeded = "API Connection succeeded";

    public const string NotSetUp = "URL and/or Token not setup";

    public const string NotSetUpCorrectly = "URL and/or Token not setup correctly";

    public const string SlackNotSupported = "HomePort doesn't send its logs to Slack";

    public static RouteGroupBuilder MapTestCompat(this RouteGroupBuilder api)
    {
        api.MapPost("/test/plex", (Delegate)PlexAsync)
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(PlexWidget.Type);
        foreach (var app in new[] { JellyfinWidget.App, EmbyWidget.App })
        {
            api.MapPost($"/test/{app.Type}", (Delegate)((HttpContext http) => MediaServerAsync(http, app)))
                .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(app.Type);
        }

        api.MapPost("/test/iframe", IframeAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPost("/test/slack-logs", () => OrganizrResponse.Error(SlackNotSupported, StatusCodes.Status501NotImplemented))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        return api;
    }

    /// <summary>Plex's test (<see cref="PlexAdmin.TestSavedAsync"/>), answered as the spec says.</summary>
    internal static async Task<IResult> PlexAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Answer(await PlexAdmin.TestSavedAsync(http.RequestServices, http.RequestAborted), "Plex");
    }

    /// <summary>
    /// The Jellyfin or Emby page's test (<see cref="MediaServerAdmin.TestSavedAsync"/>), answered like Plex's. A server
    /// that answers but has no account to show the libraries of is a 409 with the page's own words.
    /// </summary>
    internal static async Task<IResult> MediaServerAsync(HttpContext http, MediaServerApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (outcome, ok, message) = await MediaServerAdmin.TestSavedAsync(http.RequestServices, app, http.RequestAborted);
        return outcome == UpstreamOutcome.Ok && !ok ? OrganizrResponse.Error(message, StatusCodes.Status409Conflict) : Answer(outcome, app.Title);
    }

    /// <summary>
    /// Body <c>url</c>: the tab editor's frame check (<see cref="FrameCheckGate.RunAsync"/>, so the same address rules,
    /// limit and audit entry) for HomePort's origin as this request reached it. 200 when nothing stops HomePort from
    /// framing the app, 409 when the app or the browser won't allow it, 422 for an address that can't be checked,
    /// 500 when no usable answer came back. <c>data</c> holds the verdict.
    /// </summary>
    internal static async Task<IResult> IframeAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        var url = body.GetValueOrDefault("url")?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return OrganizrResponse.Error("url was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var portal = new Uri($"{http.Request.Scheme}://{http.Request.Host}");
        var komga = http.Request.Cookies[PortalMenu.KomgaCookie];
        if (await FrameCheckGate.RunAsync(http.RequestServices, CompatCaller.From(http), url, portal, komga, cancellationToken) is not { } result)
        {
            return OrganizrResponse.Error(FrameCheckGate.LimitMessage, StatusCodes.Status429TooManyRequests);
        }

        var data = new { verdict = result.Verdict.ToString().ToLowerInvariant(), suggestNewWindow = result.SuggestNewWindow };
        var notCheckable = ReferenceEquals(result, FrameCheckGate.Unfillable) || (!url.Contains('{', StringComparison.Ordinal) && !FrameCheck.IsCheckableUrl(url, out _));
        return result.Verdict switch
        {
            FrameVerdict.Allowed => OrganizrResponse.Success(data, result.Message),
            FrameVerdict.Blocked => OrganizrResponse.Error(result.Message, StatusCodes.Status409Conflict, data),
            _ => OrganizrResponse.Error(result.Message, notCheckable ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status500InternalServerError, data),
        };
    }

    /// <summary>The settings tests' answers (docs/spec/api/settings.md, <c>POST /test/plex</c>); null means nothing to test with.</summary>
    internal static IResult Answer(UpstreamOutcome? outcome, string title) => outcome switch
    {
        null => OrganizrResponse.Error(NotSetUp, StatusCodes.Status422UnprocessableEntity),
        UpstreamOutcome.Ok => OrganizrResponse.Success(message: Succeeded),
        UpstreamOutcome.Unreachable => OrganizrResponse.Error($"{title} connection error", StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error(NotSetUpCorrectly, StatusCodes.Status422UnprocessableEntity),
    };
}
