using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Monitorr;

/// <summary>
/// <c>GET /api/v2/homepage/monitorr/data</c> (docs/spec/api/index.md): the item gate, then the services from Monitorr's
/// service loop. The spec doesn't give the data's shape; it's <c>{"services": [{name, status, statusText, link, ping}],
/// "options": {...}}</c> (see <see cref="MonitorrCard.Compat"/>).
/// </summary>
internal static class MonitorrCompat
{
    /// <summary>The message for both an answer that isn't Monitorr's service list (409) and no answer (500).</summary>
    public const string ConnectionError = "Monitorr connection error";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/monitorr/data", (Delegate)GetDataAsync).WithWidgetErrors(MonitorrWidget.TypeId);

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, MonitorrWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach Monitorr: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, reading) = await MonitorrFeed.LoadSavedAsync(context!);
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(MonitorrCard.Compat(reading, settings)),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
