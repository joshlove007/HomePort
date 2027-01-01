using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ombi;
using HomePort.Web.Admin;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Ombi;

/// <summary>
/// Organizr's <c>/api/v2/homepage/ombi/...</c> routes and <c>POST /api/v2/test/ombi</c> (docs/spec/api/index.md). The
/// spec only names them and their item gate, so what they answer is HomePort's choice: <c>{"content": [...], "total":
/// n}</c> lists in Organizr's envelope, never Ombi's own objects (which carry other people's emails), and every change
/// limited as <see cref="RequestGate"/> describes. A series request's id is its child request's (one person's request),
/// as Ombi's approve and deny calls take it; new requests take a TMDB id for a movie and a TVDB id for a series.
/// </summary>
internal static class OmbiCompat
{
    public const string ResponseError = "Ombi response error - Check URL and API key";

    private const string Requests = "/homepage/ombi/requests";

    public static void Map(RouteGroupBuilder api)
    {
        const string type = OmbiWidget.TypeId;
        api.MapGet(Requests + "/{kind?}/{limit?}/{offset?}", ListAsync).WithWidgetErrors(type);
        foreach (var action in new[] { "approve", "available", "unavailable" })
        {
            api.MapPost(Requests + "/{kind}/{id}/" + action, (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, action)).WithWidgetErrors(type);
        }

        api.MapPut(Requests + "/{kind}/{id}/deny", (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, "deny")).WithWidgetErrors(type);
        api.MapDelete(Requests + "/{kind}/{id}", (HttpContext http, string kind, string id) => ManageAsync(http, kind, id, "delete")).WithWidgetErrors(type);
        api.MapPost(Requests + "/{kind}/{id}", CreateAsync).WithWidgetErrors(type);
        api.MapPost("/test/ombi", (Delegate)TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(type);
    }

    /// <summary>
    /// The requests the caller may see, newest first: <c>kind</c> <c>movie</c> or <c>tv</c> (anything else is both),
    /// <c>limit</c> 1 to 100 (default <c>ombiLimit</c>), <c>offset</c>.
    /// </summary>
    internal static async Task<IResult> ListAsync(HttpContext http, string? kind, string? limit, string? offset)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OmbiWidget.TypeId, null, manage: false);
        if (failure is not null)
        {
            return failure;
        }

        var connection = await OmbiSource.OpenAsync(context!);
        var options = OmbiSource.Options(connection.Settings);
        var take = Number(limit, 1, RequestOptions.MaxLimit) ?? options.ListLimit;
        var skip = Number(offset, 0, 100_000) ?? 0;
        try
        {
            var (requests, total, unlinked) = await OmbiSource.ListAsync(connection, who!, RequestGate.MediaType(kind) ?? "all", take, skip, http.RequestAborted);
            var showRequester = who!.IsManager || options.LimitUser;
            var content = requests.Select(r => Item(r, showRequester, connection.Settings.Alias)).ToList();
            return OrganizrResponse.Success(new Dictionary<string, object?> { ["content"] = content, ["total"] = total }, unlinked ? OmbiSource.Unlinked : null);
        }
        catch (IntegrationException exception) when (exception.Status is not null)
        {
            return OrganizrResponse.Error(ResponseError, StatusCodes.Status409Conflict);
        }
    }

    /// <summary>A new request: a movie by TMDB id, a series by TVDB id (seasons as <c>ombiTvDefault</c> says).</summary>
    internal static async Task<IResult> CreateAsync(HttpContext http, string kind, string id)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OmbiWidget.TypeId, OmbiEndpoints.RequestRuleAsync, manage: false);
        if (failure is not null)
        {
            return failure;
        }

        if (Validate(kind, id) is { } invalid)
        {
            return invalid;
        }

        var type = RequestGate.MediaType(kind)!;
        var mediaId = RequestGate.Id(id)!.Value;
        var connection = await OmbiSource.OpenAsync(context!);
        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var result = await OmbiSource.CreateAsync(connection, who!, type, mediaId, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, "create", $"Ombi {type} {mediaId}");
        }

        return result.ToCompat();
    }

    internal static async Task<IResult> ManageAsync(HttpContext http, string kind, string id, string action)
    {
        var (who, context, failure) = await RequestGate.CompatAsync(http, OmbiWidget.TypeId, null, manage: true);
        if (failure is not null)
        {
            return failure;
        }

        if (Validate(kind, id) is { } invalid)
        {
            return invalid;
        }

        var type = RequestGate.MediaType(kind)!;
        var requestId = RequestGate.Id(id)!.Value;
        var connection = await OmbiSource.OpenAsync(context!);
        if (await SaveCheck.RefusalAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        var result = await OmbiSource.ManageAsync(connection, type, action, requestId, http.RequestAborted);
        if (result.Ok)
        {
            await who!.AuditAsync(http, action, $"Ombi {type} request {requestId}");
        }

        return result.ToCompat();
    }

    /// <summary>Lists the movie requests with the saved settings (a Co-Admin's check that the address and API key work).</summary>
    internal static async Task<IResult> TestAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (settings, apiKey) = await OmbiSource.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (settings.Server() is null)
        {
            return OrganizrResponse.Error("Ombi URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        if (string.IsNullOrEmpty(apiKey))
        {
            return OrganizrResponse.Error("Ombi Token is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        var (ok, message) = await OmbiAdmin.TryAsync(OmbiSource.Connect(http.RequestServices, settings, apiKey), http.RequestAborted);
        return ok ? OrganizrResponse.Success(message: "API Connection succeeded") : OrganizrResponse.Error(message, StatusCodes.Status500InternalServerError);
    }

    /// <summary>A request as the compat list shows it; who asked only to Co-Admins and Admins, or on a list of the caller's own.</summary>
    private static Dictionary<string, object?> Item(OmbiRequest request, bool showRequester, bool alias) => new()
    {
        ["id"] = request.Id,
        ["type"] = request.Type,
        ["title"] = request.Title,
        ["year"] = request.Year,
        [request.Type == "tv" ? "tvDbId" : "theMovieDbId"] = request.MediaId,
        ["approved"] = request.Approved,
        ["available"] = request.Available,
        ["denied"] = request.Denied,
        ["requestedDate"] = request.Requested?.ToString("O", CultureInfo.InvariantCulture),
        ["requestedUser"] = showRequester ? request.RequestedBy?.DisplayName(alias) : null,
    };

    private static IResult? Validate(string kind, string id) =>
        RequestGate.MediaType(kind) is null ? OrganizrResponse.Error("type is invalid", StatusCodes.Status422UnprocessableEntity)
        : RequestGate.Id(id) is null ? OrganizrResponse.Error("id is invalid", StatusCodes.Status422UnprocessableEntity)
        : null;

    private static int? Number(string? value, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max ? number : null;
}
