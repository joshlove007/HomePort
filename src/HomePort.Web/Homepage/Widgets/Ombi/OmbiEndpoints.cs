using HomePort.Data;
using HomePort.Integrations.Ombi;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Ombi;

/// <summary>
/// The Ombi card's own routes, used by js/widgets/requests.js: search, request, and approve/decline/delete for
/// Co-Admins and Admins. Each needs homepage.js's header (so another site can't send them with a visitor's cookie) and
/// HomePort's own origin, then the checks in <see cref="RequestGate"/>.
/// </summary>
internal static class OmbiEndpoints
{
    public const string SearchPath = "/homepage/ombi/search";

    public const string RequestPath = "/homepage/ombi/request";

    public const string ManagePath = "/homepage/ombi/manage";

    /// <summary>Per media type: a search asks Ombi for movies and for series.</summary>
    public const int MaxSearchResults = 10;

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(SearchPath, SearchAsync).WithWidgetErrors(OmbiWidget.TypeId).RequireHomepageHeader();
        app.MapPost(RequestPath, (Delegate)RequestAsync).WithWidgetErrors(OmbiWidget.TypeId).RequireHomepageHeader();
        app.MapPost(ManagePath, (Delegate)ManageAsync).WithWidgetErrors(OmbiWidget.TypeId).RequireHomepageHeader();
    }

    internal static async Task<IResult> SearchAsync(HttpContext http, string? q)
    {
        var (settings, apiKey) = await OmbiSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        var (_, failure) = await RequestGate.NativeAsync(http, OmbiWidget.TypeId, RequestRule(settings), manage: false);
        if (failure is not null)
        {
            return failure;
        }

        if (RequestGate.Query(q) is not { } query)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, $"Type 2 to {RequestGate.MaxQueryLength} characters to search.");
        }

        var connection = OmbiSource.Connect(http.RequestServices, settings, apiKey);
        var rows = new List<object>();
        foreach (var type in new[] { "movie", "tv" })
        {
            var results = await connection.Client.SearchAsync(connection.ApiKey, type, query, http.RequestAborted);
            rows.AddRange(results.Take(MaxSearchResults).Select(r => RequestCard.SearchRow(r.Id, r.Type, r.Title, r.Year,
                r.Available ? "Available" : r.Requested ? "Requested" : null, !r.Available && !r.Requested)));
        }

        return Results.Json(new { results = rows, empty = rows.Count == 0 });
    }

    internal static async Task<IResult> RequestAsync(HttpContext http)
    {
        var (settings, apiKey) = await OmbiSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        var (who, failure) = await RequestGate.NativeAsync(http, OmbiWidget.TypeId, RequestRule(settings), manage: false);
        if (failure is not null)
        {
            return failure;
        }

        var body = await RequestGate.ReadBodyAsync(http.Request);
        if (RequestGate.MediaType(body.GetValueOrDefault("type")) is not { } type || RequestGate.Id(body.GetValueOrDefault("id")) is not { } id)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, "Send the type (movie or tv) and id of the title to request.");
        }

        var connection = OmbiSource.Connect(http.RequestServices, settings, apiKey);
        var result = await OmbiSource.CreateAsync(connection, who!, type, id, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, "create", $"Ombi {type} {id}");
        }

        return result.ToNative();
    }

    internal static async Task<IResult> ManageAsync(HttpContext http)
    {
        var (who, failure) = await RequestGate.NativeAsync(http, OmbiWidget.TypeId, null, manage: true);
        if (failure is not null)
        {
            return failure;
        }

        var body = await RequestGate.ReadBodyAsync(http.Request);
        var action = body.GetValueOrDefault("action");
        if (action is not ("approve" or "deny" or "delete") || RequestGate.MediaType(body.GetValueOrDefault("type")) is not { } type ||
            RequestGate.Id(body.GetValueOrDefault("id")) is not { } id)
        {
            return RequestGate.Error(StatusCodes.Status422UnprocessableEntity, "Send the request's type and id and an action: approve, deny or delete.");
        }

        var connection = await OmbiSource.OpenAsync(http.RequestServices, http.RequestAborted);
        var result = await OmbiSource.ManageAsync(connection, type, action, id, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, action, $"Ombi {type} request {id}");
        }

        return result.ToNative();
    }

    /// <summary>
    /// <c>homepageOmbiRequestAuth</c> as a gate rule. Routes take it from the snapshot they then talk to Ombi with
    /// (<see cref="OmbiSource.ReadSavedAsync"/>), so a save in between can't allow one request with old settings and send
    /// it with new ones.
    /// </summary>
    internal static HomepageGateRule RequestRule(OmbiSettings settings) => RequestGate.RequestRule(OmbiWidget.RequestKey, settings.RequestGroupId);
}
