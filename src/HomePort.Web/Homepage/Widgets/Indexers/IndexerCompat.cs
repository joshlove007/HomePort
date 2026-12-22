using HomePort.Data;
using HomePort.Integrations.Indexers;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>
/// The Organizr routes for Jackett and Prowlarr (docs/spec/homepage.md rows 29 and 30, docs/spec/api/index.md):
/// <c>GET /api/v2/homepage/&lt;app&gt;/{query}</c>, <c>POST /api/v2/homepage/&lt;app&gt;/download/</c> and
/// <c>POST /api/v2/test/&lt;app&gt;</c>. The spec gives neither the payloads nor the download's body; HomePort's choices
/// (see <see cref="IndexerRows"/>): Jackett's results keep Jackett's field names and the download takes the result's
/// <c>link</c> (its <c>BlackholeLink</c>); Prowlarr's keep Prowlarr's and the download takes the result's <c>token</c>.
/// Sending on needs the item gate, the app's <c>homepage&lt;App&gt;BackholeDownload</c> switch and level 1.
/// </summary>
internal static class IndexerCompat
{
    public static void Map(RouteGroupBuilder api, IndexerApp app)
    {
        api.MapGet($"/homepage/{app.Type}/{{query}}", (HttpContext http, string query) => SearchAsync(http, app, query))
            .WithWidgetErrors(app.Type);
        api.MapPost($"/homepage/{app.Type}/download", (Delegate)((HttpContext http) => SendAsync(http, app)))
            .RequireCompatFormKey().WithWidgetErrors(app.Type);
        api.MapPost($"/test/{app.Type}", (Delegate)((HttpContext http) => TestAsync(http, app)))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(app.Type);
    }

    internal static async Task<IResult> SearchAsync(HttpContext http, IndexerApp app, string query)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Type);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each search reaches the app: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        if (RequestGate.Query(query) is not { } text)
        {
            return OrganizrResponse.Error($"Search for 2 to {RequestGate.MaxQueryLength} characters", StatusCodes.Status422UnprocessableEntity);
        }

        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(context!, app);
        if (settings.Server() is not { } server || !IndexerSource.IsUsableKey(apiKey))
        {
            return KeyError(app);
        }

        var answer = await IndexerSource.SearchAsync(http.RequestServices, app, server, apiKey!, text, http.RequestAborted);
        if (answer.Releases is not { } releases)
        {
            return Upstream.Failure(answer.Status) == UpstreamOutcome.Refused
                ? KeyError(app)
                : OrganizrResponse.Error($"{app.Title} response error - Check URL", StatusCodes.Status500InternalServerError);
        }

        var canSend = settings.BlackholeDownload && CompatCaller.From(http).Meets(GroupLevels.CoAdmin);
        return OrganizrResponse.Success(app == IndexerApp.Jackett
            ? IndexerRows.JackettCompat(releases, canSend)
            : IndexerRows.ProwlarrCompat(http.RequestServices, server, apiKey!, releases, canSend));
    }

    internal static async Task<IResult> SendAsync(HttpContext http, IndexerApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Type, context => IndexerEndpoints.SendRulesAsync(context, app, send: true));
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var field = app == IndexerApp.Jackett ? "link" : "token";
        var body = await IndexerEndpoints.ReadBodyAsync(http.Request);
        if (body?.Text(field) is not { Length: > 0 } key)
        {
            return OrganizrResponse.Error($"{field} was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var saved = await IndexerSource.ReadSavedAsync(context!, app);
        var (outcome, message) = await IndexerEndpoints.SendSavedAsync(http, app, saved, CompatCaller.From(http), key);
        return outcome switch
        {
            IndexerSendOutcome.Sent => OrganizrResponse.Success(message: message),
            IndexerSendOutcome.Invalid => OrganizrResponse.Error($"{field} is invalid", StatusCodes.Status422UnprocessableEntity),
            IndexerSendOutcome.Refused => KeyError(app),
            IndexerSendOutcome.Expired => OrganizrResponse.Error(message, StatusCodes.Status409Conflict),
            _ => OrganizrResponse.Error(message, StatusCodes.Status500InternalServerError),
        };
    }

    /// <summary>One uncached call with the saved settings: Jackett's indexer list, or Prowlarr's indexers.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http, IndexerApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(http.RequestServices, app, http.RequestAborted);
        if (IndexerSource.MissingSetting(app, settings, apiKey) is not null)
        {
            return OrganizrResponse.Error(ArrCompat.NotSetUp, StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var (ok, _) = await IndexerAdmin.ProbeAsync(http.RequestServices, app, settings.Server()!, apiKey!, http.RequestAborted);
            return ok == UpstreamOutcome.Ok
                ? OrganizrResponse.Success(message: ArrCompat.TestSucceeded)
                : OrganizrResponse.Error(ArrCompat.NotSetUpCorrectly, StatusCodes.Status422UnprocessableEntity);
        }
        catch (Exception exception) when (Upstream.OutcomeOf(exception) == UpstreamOutcome.Unreachable && !http.RequestAborted.IsCancellationRequested)
        {
            return OrganizrResponse.Error($"{app.Title} connection error", StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult KeyError(IndexerApp app) =>
        OrganizrResponse.Error($"{app.Title} response error - Check API key", StatusCodes.Status409Conflict);
}
