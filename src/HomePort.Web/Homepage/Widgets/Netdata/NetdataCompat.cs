using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>
/// <c>GET /api/v2/homepage/netdata/data</c> (docs/spec/api/index.md): the item gate, then the latest value of every
/// enabled chart slot. The spec doesn't give the data's shape; it's a list, see <see cref="NetdataCard.Compat"/>.
/// </summary>
internal static class NetdataCompat
{
    /// <summary>The message for both an answer that isn't chart data (409) and no answer (500), as Speedtest has it.</summary>
    public const string ConnectionError = "Netdata connection error";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/netdata/data", (Delegate)GetDataAsync).WithWidgetErrors(NetdataWidget.TypeId);

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, NetdataWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach Netdata (up to seven queries): a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (slots, reading) = await NetdataFeed.LoadSavedAsync(context!.Services, http.RequestAborted);
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(NetdataCard.Compat(slots, reading)),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
