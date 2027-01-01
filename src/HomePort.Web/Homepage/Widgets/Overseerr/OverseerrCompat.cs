using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Admin;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>
/// Organizr's <c>/api/v2/homepage/overseerr/...</c> routes and <c>POST /api/v2/test/overseerr</c> (docs/spec/api/index.md).
/// The spec only names them and their item gate, so what they answer is HomePort's choice: <c>{"content": [...],
/// "total": n}</c> lists in Organizr's envelope, never Seerr's own objects (which carry other people's emails), and every
/// change limited as <see cref="RequestGate"/> describes. Ids are Seerr's request ids, or TMDB ids for new requests and
/// metadata.
/// </summary>
internal static class OverseerrCompat
{
    public const string ResponseError = "Overseerr response error - Check URL and API key";

    private const string Requests = "/homepage/overseerr/requests";

    public static void Map(RouteGroupBuilder api)
    {
        const string type = OverseerrWidget.TypeId;
        api.MapGet(Requests + "/{kind?}/{limit?}/{offset?}", ListAsync).WithWidgetErrors(type);
        api.MapGet("/homepage/overseerr/metadata/{kind}/{id}", MetadataAsync).WithWidgetErrors(type);
        foreach (var action in new[] { "approve", "available", "unavailable", "pending" })
        {
            api.MapPost(Requests + "/{kind}/{id}/" + action, (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, action)).WithWidgetErrors(type);
        }

        api.MapPut(Requests + "/{kind}/{id}/deny", (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, "deny")).WithWidgetErrors(type);
        api.MapDelete(Requests + "/{kind}/{id}", (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, "delete")).WithWidgetErrors(type);
        api.MapPost(Requests + "/{kind}/{id}/{seasons?}", CreateAsync).WithWidgetErrors(type);
        api.MapPost("/test/overseerr", (Delegate)TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(type);
    }

    /// <summary>
    /// The requests the caller may see, newest first: <c>kind</c> <c>movie</c> or <c>tv</c> (anything else is both),
    /// <c>limit</c> 1 to 100 (default <c>overseerrLimit</c>), <c>offset</c>.
    /// </summary>
    internal static async Task<IResult> ListAsync(HttpContext http, string? kind, string? limit, string? offset)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OverseerrWidget.TypeId, null, manage: false);
        if (failure is not null)
        {
            return failure;
        }

        var connection = await OverseerrSource.OpenAsync(context!);
        var options = OverseerrSource.Options(connection.Options);
        var take = Number(limit, 1, RequestOptions.MaxLimit) ?? options.ListLimit;
        var skip = Number(offset, 0, 100_000) ?? 0;
        try
        {
            var (requests, total, unlinked) = await OverseerrSource.ListAsync(connection, who!, RequestGate.MediaType(kind) ?? "all", take, skip, http.RequestAborted);
            var content = requests.Select(r => Item(r, who!.IsManager || options.LimitUser)).ToList();
            return OrganizrResponse.Success(new Dictionary<string, object?> { ["content"] = content, ["total"] = total }, unlinked ? OverseerrSource.Unlinked : null);
        }
        catch (IntegrationException exception) when (exception.Status is not null)
        {
            return OrganizrResponse.Error(ResponseError, StatusCodes.Status409Conflict);
        }
    }

    /// <summary>A movie's or series' details by TMDB id, trimmed to what a request card shows.</summary>
    internal static async Task<IResult> MetadataAsync(HttpContext http, string kind, string id)
    {
        var (_, context, failure) = await RequestGate.CompatAsync(http, OverseerrWidget.TypeId, null, manage: false);
        if (failure is not null)
        {
            return failure;
        }

        if (Validate(kind, id) is { } invalid)
        {
            return invalid;
        }

        var connection = await OverseerrSource.OpenAsync(context!);
        SeerrTitle? title;
        try
        {
            title = await connection.Client.GetTitleAsync(connection.Caller, RequestGate.MediaType(kind)!, RequestGate.Id(id)!.Value, http.RequestAborted);
        }
        catch (IntegrationException exception) when (exception.Status is StatusCodes.Status404NotFound)
        {
            title = null;
        }

        return title is null
            ? OrganizrResponse.Error("Media not found", StatusCodes.Status404NotFound)
            : OrganizrResponse.Success(new Dictionary<string, object?>
            {
                ["id"] = title.TmdbId,
                ["type"] = title.MediaType,
                ["title"] = title.Title,
                ["year"] = title.Year,
                ["overview"] = title.Overview,
                ["posterPath"] = title.PosterPath,
                ["mediaStatus"] = title.MediaStatus,
                ["seasons"] = title.Seasons.Select(s => new Dictionary<string, object?> { ["seasonNumber"] = s.Number, ["name"] = s.Name, ["episodeCount"] = s.Episodes }).ToList(),
            });
    }

    /// <summary>A new request for a TMDB id; <c>seasons</c> is <c>all</c> or a comma list (default <c>overseerrTvDefault</c>).</summary>
    internal static async Task<IResult> CreateAsync(HttpContext http, string kind, string id, string? seasons)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OverseerrWidget.TypeId, OverseerrEndpoints.RequestRuleAsync, manage: false);
        if (failure is not null)
        {
            return failure;
        }

        if (Validate(kind, id) is { } invalid)
        {
            return invalid;
        }

        List<int>? wanted = null;
        if (seasons is not null && (wanted = RequestGate.Seasons(seasons)) is null)
        {
            return OrganizrResponse.Error("seasons is invalid", StatusCodes.Status422UnprocessableEntity);
        }

        var type = RequestGate.MediaType(kind)!;
        var tmdbId = RequestGate.Id(id)!.Value;
        var connection = await OverseerrSource.OpenAsync(context!);
        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var result = await OverseerrSource.CreateAsync(connection, who!, type, tmdbId, wanted, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, "create", $"Seerr {type} {tmdbId}");
        }

        return result.ToCompat();
    }

    internal static async Task<IResult> ManageAsync(HttpContext http, string kind, string id, string action)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OverseerrWidget.TypeId, null, manage: true);
        if (failure is not null)
        {
            return failure;
        }

        if (Validate(kind, id) is { } invalid)
        {
            return invalid;
        }

        var requestId = RequestGate.Id(id)!.Value;
        var connection = await OverseerrSource.OpenAsync(context!);
        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var result = await OverseerrSource.ManageAsync(connection, action, requestId, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, action, $"Seerr request {requestId}");
        }

        return result.ToCompat();
    }

    /// <summary>Lists one request with the saved settings (a Co-Admin's check that the address and API key work).</summary>
    internal static async Task<IResult> TestAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (sso, apiKey, options) = await OverseerrSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (sso.ApiUrl is null)
        {
            return OrganizrResponse.Error("Overseerr URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        if (string.IsNullOrEmpty(apiKey))
        {
            return OrganizrResponse.Error("Overseerr Token is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        var (ok, message) = await OverseerrAdmin.TryAsync(OverseerrSource.Connect(http.RequestServices, sso, apiKey, options), http.RequestAborted);
        return ok ? OrganizrResponse.Success(message: "API Connection succeeded") : OrganizrResponse.Error(message, StatusCodes.Status500InternalServerError);
    }

    /// <summary>A request as the compat list shows it; who asked only to Co-Admins and Admins, or on a list of the caller's own.</summary>
    private static Dictionary<string, object?> Item(SeerrRequest request, bool showRequester) => new()
    {
        ["id"] = request.Id,
        ["type"] = request.MediaType,
        ["tmdbId"] = request.TmdbId,
        ["status"] = request.Status,
        ["mediaStatus"] = request.MediaStatus,
        ["is4k"] = request.Is4k,
        ["seasons"] = request.Seasons,
        ["createdAt"] = request.Created?.ToString("O", CultureInfo.InvariantCulture),
        ["requestedBy"] = showRequester && request.RequestedBy is { } user
            ? new Dictionary<string, object?> { ["id"] = user.Id, ["displayName"] = user.DisplayName }
            : null,
    };

    private static IResult? Validate(string kind, string id) =>
        RequestGate.MediaType(kind) is null ? OrganizrResponse.Error("type is invalid", StatusCodes.Status422UnprocessableEntity)
        : RequestGate.Id(id) is null ? OrganizrResponse.Error("id is invalid", StatusCodes.Status422UnprocessableEntity)
        : null;

    private static int? Number(string? value, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max ? number : null;
}
