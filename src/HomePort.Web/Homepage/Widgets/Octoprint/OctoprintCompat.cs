using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Octoprint;

/// <summary>
/// <c>GET /api/v2/homepage/octoprint/data</c> (docs/spec/api/index.md): the item gate, then the job and printer from
/// OctoPrint. The spec doesn't give the data's shape; it's OctoPrint's own <c>job</c> and <c>printer</c> objects, cut
/// down (see <see cref="OctoprintCard.Compat"/>), plus <c>options</c>.
/// </summary>
internal static class OctoprintCompat
{
    public const string ConnectionError = "Octoprint connection error";

    public const string KeyError = "Octoprint response error - Check API key";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/octoprint/data", (Delegate)GetDataAsync).WithWidgetErrors(OctoprintWidget.TypeId);

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, OctoprintWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach OctoPrint: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, reading) = await OctoprintFeed.LoadSavedAsync(context!);
        return reading switch
        {
            { Outcome: UpstreamOutcome.Ok, Status: { } status } => OrganizrResponse.Success(OctoprintCard.Compat(status, settings)),
            { Outcome: UpstreamOutcome.Refused } => OrganizrResponse.Error(KeyError, StatusCodes.Status409Conflict),
            { Outcome: UpstreamOutcome.Unreachable } => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
