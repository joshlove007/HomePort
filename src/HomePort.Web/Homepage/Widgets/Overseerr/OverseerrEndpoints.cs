using HomePort.Data;
using HomePort.Integrations.Seerr;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>
/// The Seerr card's own routes, used by js/widgets/requests.js: search, request, and approve/decline/delete for
/// Co-Admins and Admins. Each needs homepage.js's header (so another site can't send them with a visitor's cookie) and
/// HomePort's own origin, then the checks in <see cref="RequestGate"/>.
/// </summary>
internal static class OverseerrEndpoints
{
    public const string SearchPath = "/homepage/overseerr/search";

    public const string RequestPath = "/homepage/overseerr/request";

    public const string ManagePath = "/homepage/overseerr/manage";

    public const int MaxSearchResults = 20;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(SearchPath, SearchAsync).WithWidgetErrors(OverseerrWidget.TypeId).RequireHomepageHeader();
        app.MapPost(RequestPath, (Delegate)RequestAsync).WithWidgetErrors(OverseerrWidget.TypeId).RequireHomepageHeader();
        app.MapPost(ManagePath, (Delegate)ManageAsync).WithWidgetErrors(OverseerrWidget.TypeId).RequireHomepageHeader();
    }

    internal static async Task<IResult> SearchAsync(HttpContext http, string? q)
    {
        var (sso, apiKey, options) = await OverseerrSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        var (_, failure) = await RequestGate.NativeAsync(http, OverseerrWidget.TypeId, RequestRule(options), manage: false);
        if (failure is not null)
        {
            return failure;
        }

        if (RequestGate.Query(q) is not { } query)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, $"Type 2 to {RequestGate.MaxQueryLength} characters to search.");
        }

        var connection = OverseerrSource.Connect(http.RequestServices, sso, apiKey, options);
        var results = (await connection.Client.SearchAsync(connection.Caller, query, http.RequestAborted)).Take(MaxSearchResults).ToList();
        var rows = new List<object>();
        foreach (var r in results)
        {
            // The availability that matters is the one a request from here would ask for: 4K when creating would.
            var status = await OverseerrSource.Wants4kAsync(connection, r.MediaType, http.RequestAborted) ? r.MediaStatus4k : r.MediaStatus;
            rows.Add(RequestCard.SearchRow(r.TmdbId, r.MediaType, r.Title, r.Year, OverseerrSource.MediaStatus(status),
                status is SeerrClient.MediaUnknown or SeerrClient.MediaDeleted or SeerrClient.MediaPartiallyAvailable));
        }

        return Results.Json(new { results = rows, empty = rows.Count == 0 });
    }

    internal static async Task<IResult> RequestAsync(HttpContext http)
    {
        var (sso, apiKey, options) = await OverseerrSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        var (who, failure) = await RequestGate.NativeAsync(http, OverseerrWidget.TypeId, RequestRule(options), manage: false);
        if (failure is not null)
        {
            return failure;
        }

        var body = await RequestGate.ReadBodyAsync(http.Request);
        if (RequestGate.MediaType(body.GetValueOrDefault("type")) is not { } type || RequestGate.Id(body.GetValueOrDefault("id")) is not { } id)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, "Send the type (movie or tv) and id of the title to request.");
        }

        var connection = OverseerrSource.Connect(http.RequestServices, sso, apiKey, options);
        var result = await OverseerrSource.CreateAsync(connection, who!, type, id, null, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, "create", $"Seerr {type} {id}");
        }

        return result.ToNative();
    }

    internal static async Task<IResult> ManageAsync(HttpContext http)
    {
        var (who, failure) = await RequestGate.NativeAsync(http, OverseerrWidget.TypeId, null, manage: true);
        if (failure is not null)
        {
            return failure;
        }

        var body = await RequestGate.ReadBodyAsync(http.Request);
        var action = body.GetValueOrDefault("action");
        if (action is not ("approve" or "deny" or "delete") || RequestGate.Id(body.GetValueOrDefault("id")) is not { } id)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, "Send the request's id and an action: approve, deny or delete.");
        }

        var connection = await OverseerrSource.OpenAsync(http.RequestServices, http.RequestAborted);
        var result = await OverseerrSource.ManageAsync(connection, action, id, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, action, $"Seerr request {id}");
        }

        return result.ToNative();
    }

    /// <summary>
    /// <c>homepageOverseerrRequestAuth</c> as a gate rule. Routes take it from the snapshot they then talk to Seerr with
    /// (<see cref="OverseerrSource.ReadSavedAsync"/>), so a save in between can't allow one request with old settings and
    /// send it with new ones.
    /// </summary>
    internal static HomepageGateRule RequestRule(OverseerrSettings options) => RequestGate.RequestRule(OverseerrWidget.RequestKey, options.RequestGroupId);
}
