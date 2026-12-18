using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.HealthChecks;

/// <summary>
/// <c>GET /api/v2/homepage/healthchecks[/{tags}]</c> (docs/spec/api/index.md): the item gate, then the checks of the
/// configured project(s) as a list with healthchecks.io's field names (the spec doesn't give the shape). The path's tags
/// only filter that list; HomePort always asks healthchecks for the configured tags.
/// </summary>
internal static class HealthChecksCompat
{
    /// <summary>The message for both an answer that isn't a list of checks (409) and no answer (500), as Speedtest has it.</summary>
    public const string ConnectionError = "HealthChecks connection error";

    public const string InvalidTags = "Too many or too long tags";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/healthchecks", (Delegate)((HttpContext http) => GetChecksAsync(http, null))).WithWidgetErrors(HealthChecksWidget.TypeId);
        api.MapGet("/homepage/healthchecks/{tags}", (HttpContext http, string tags) => GetChecksAsync(http, tags)).WithWidgetErrors(HealthChecksWidget.TypeId);
    }

    internal static async Task<IResult> GetChecksAsync(HttpContext http, string? tags)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, HealthChecksWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach healthchecks: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        if (HealthChecksCard.FilterTags(tags) is not { } filter)
        {
            return OrganizrResponse.Error(InvalidTags, StatusCodes.Status422UnprocessableEntity);
        }

        var (_, reading) = await HealthChecksFeed.LoadSavedAsync(context!.Services, http.RequestAborted);
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(HealthChecksCard.Compat(HealthChecksCard.WithTags(reading.Checks, filter))),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
