using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.PromPage;

/// <summary>
/// <c>GET /api/v2/homepage/prompage/data</c> (docs/spec/api/index.md, "item (enabled only)"): Organizr only checks the
/// switch, HomePort runs the whole item gate (its group as well), then reads PromPage's services. The spec doesn't give
/// the data's shape; it's <c>{"services": [{name, group, status, uptime}], "options": {...}}</c>, the services as
/// PromPage's own API lists them (see <see cref="PromPageCard.Compat"/>).
/// </summary>
internal static class PromPageCompat
{
    /// <summary>The message for both an answer that isn't PromPage's service list (409) and no answer (500).</summary>
    public const string ConnectionError = "PromPage connection error";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/prompage/data", (Delegate)GetDataAsync).WithWidgetErrors(PromPageWidget.TypeId);

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, PromPageWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach PromPage: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, reading) = await PromPageFeed.LoadSavedAsync(context!);
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(PromPageCard.Compat(reading, settings)),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
