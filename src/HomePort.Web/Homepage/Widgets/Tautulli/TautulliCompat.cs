using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Tautulli;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>
/// Tautulli's Organizr routes (docs/spec/api/index.md): <c>GET /api/v2/homepage/tautulli/data</c> (the item gate),
/// <c>GET /api/v2/homepage/tautulli/names</c> (Co-Admin) and <c>POST /api/v2/test/tautulli</c> (Co-Admin). The spec
/// names them without a payload, so the data is HomePort's own: Tautulli's rows with a fixed set of fields, only the
/// blocks the caller may see. Their <c>thumb</c>, <c>grandparent_thumb</c> and <c>art</c> paths load through the image proxy
/// (<c>source=tautulli</c>) for the same caller. The reads share <see cref="TautulliFeed"/>'s cache, so they can't be used to load Tautulli.
/// </summary>
internal static class TautulliCompat
{
    public const string ResponseError = "Tautulli response error - Check URL and API key";

    public const string ConnectionError = "Tautulli connection error - Check URL";

    private static readonly string[] MediaFields =
        ["rating_key", "section_id", "media_type", "title", "year", "thumb", "grandparent_thumb", "art", "content_rating", "rating",
         "total_plays", "total_duration", "users_watched", "last_play"];

    // No user_thumb: pictures on plex.tv would load in the browser from outside the image proxy.
    private static readonly string[] UserFields = ["user", "friendly_name", "user_id", "total_plays", "total_duration", "last_play"];

    private static readonly string[] PlatformFields = ["platform", "platform_name", "total_plays", "total_duration", "last_play"];

    private static readonly string[] LibraryFields =
        ["section_id", "section_name", "section_type", "count", "parent_count", "child_count", "plays", "duration", "last_accessed", "last_played"];

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/tautulli/data", (Delegate)GetDataAsync).WithWidgetErrors(TautulliWidget.TypeId);
        api.MapGet("/homepage/tautulli/names", (Delegate)GetNamesAsync).RequireCompatGroup(GroupLevels.CoAdmin).WithWidgetErrors(TautulliWidget.TypeId);
        api.MapPost("/test/tautulli", (Delegate)TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(TautulliWidget.TypeId);
    }

    /// <summary><c>{"homestats": [...], "libstats": [...], "options": {...}}</c> for the caller.</summary>
    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, TautulliWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var (settings, apiKey) = await TautulliConnection.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (TautulliConnection.From(settings, apiKey) is not { } connection)
        {
            return NotSupplied(settings, apiKey);
        }

        var stats = await http.RequestServices.GetRequiredService<TautulliFeed>().GetStatsAsync(http.RequestServices, connection, http.RequestAborted);
        return stats.Outcome switch
        {
            TautulliOutcome.Ok => OrganizrResponse.Success(Data(stats, settings, context!.CallerGroupId)),
            TautulliOutcome.BadAnswer => OrganizrResponse.Error(ResponseError, StatusCodes.Status409Conflict),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
        };
    }

    /// <summary>Plex user name to Tautulli friendly name, as Organizr keeps them for the Plex card's stream names.</summary>
    internal static async Task<IResult> GetNamesAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (settings, apiKey) = await TautulliConnection.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (TautulliConnection.From(settings, apiKey) is not { } connection)
        {
            return NotSupplied(settings, apiKey);
        }

        var names = await http.RequestServices.GetRequiredService<TautulliFeed>().GetNamesAsync(http.RequestServices, connection, http.RequestAborted);
        return names is null
            ? OrganizrResponse.Error(ResponseError, StatusCodes.Status409Conflict)
            : OrganizrResponse.Success(new SortedDictionary<string, string>(names.ToDictionary(), StringComparer.Ordinal));
    }

    /// <summary>Reads the stats with the saved settings, bypassing the cache, so it really tries.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (settings, apiKey) = await TautulliConnection.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (TautulliConnection.From(settings, apiKey) is not { } connection)
        {
            return OrganizrResponse.Error(settings.Server() is null ? "Tautulli URL is not defined" : "Tautulli API key is not defined",
                StatusCodes.Status422UnprocessableEntity);
        }

        TautulliStats stats;
        try
        {
            stats = await TautulliFeed.FetchStatsAsync(http.RequestServices, connection, http.RequestAborted);
        }
        catch (Exception exception) when (TautulliFeed.IsTransport(exception) && !http.RequestAborted.IsCancellationRequested)
        {
            return OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError);
        }

        return stats.Outcome == TautulliOutcome.Ok
            ? OrganizrResponse.Success(message: "API Connection succeeded")
            : OrganizrResponse.Error(ResponseError, StatusCodes.Status409Conflict);
    }

    internal static JsonObject Data(TautulliStats stats, TautulliSettings settings, int callerGroupId)
    {
        var homestats = new JsonArray();
        foreach (var (stat, statType, rows) in TautulliRows.VisibleStats(stats.HomeStats!.Value, settings, callerGroupId))
        {
            var fields = stat.IsMedia ? MediaFields : stat.Id == "top_users" ? UserFields : PlatformFields;
            homestats.Add(new JsonObject
            {
                ["stat_id"] = stat.Id,
                ["stat_type"] = statType,
                ["stat_title"] = stat.Title,
                ["rows"] = new JsonArray([.. rows.Select(row => (JsonNode)Copy(row, fields))]),
            });
        }

        var options = new JsonObject
        {
            ["title"] = settings.Header,
            ["titleToggle"] = settings.HeaderToggle,
            ["friendlyName"] = settings.FriendlyName,
            ["libraries"] = TautulliRows.ShowsLibraries(settings, callerGroupId),
        };
        foreach (var stat in TautulliRows.Stats)
        {
            options[OptionName(stat.Id)] = TautulliRows.Shows(stat, settings, callerGroupId);
        }

        return new JsonObject
        {
            ["homestats"] = homestats,
            ["libstats"] = new JsonArray([.. TautulliRows.VisibleLibraries(stats.Libraries!.Value, settings, callerGroupId).Select(row => (JsonNode)Copy(row, LibraryFields))]),
            ["options"] = options,
        };
    }

    /// <summary><c>top_movies</c> as the option Organizr calls it, <c>topMovies</c> (<c>topTV</c> for TV).</summary>
    private static string OptionName(string statId)
    {
        var parts = statId.Split('_');
        var noun = parts[1] == "tv" ? "TV" : char.ToUpperInvariant(parts[1][0]) + parts[1][1..];
        return parts[0] + noun;
    }

    /// <summary>The listed fields that are text, numbers, booleans or null; text is cut to <see cref="TautulliRows.MaxTextLength"/>.</summary>
    private static JsonObject Copy(JsonElement row, string[] fields)
    {
        var copy = new JsonObject();
        foreach (var field in fields)
        {
            if (!row.TryGetProperty(field, out var value))
            {
                continue;
            }

            copy[field] = value.ValueKind switch
            {
                JsonValueKind.String => (JsonNode?)TautulliRows.Text(row, field),
                JsonValueKind.Number => JsonValue.Create(value),
                JsonValueKind.True => (JsonNode)true,
                JsonValueKind.False => (JsonNode)false,
                _ => null,
            };
        }

        return copy;
    }

    private static IResult NotSupplied(TautulliSettings settings, string? apiKey) =>
        OrganizrResponse.Error($"{TautulliWidget.MissingSetting(settings, apiKey) ?? "tautulliURL"} was not supplied", StatusCodes.Status422UnprocessableEntity);
}
