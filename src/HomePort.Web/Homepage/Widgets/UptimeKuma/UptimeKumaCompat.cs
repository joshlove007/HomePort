using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.UptimeKuma;

/// <summary>
/// <c>GET /api/v2/homepage/kuma/data</c> (docs/spec/api/index.md): the item gate, then the monitors from Uptime Kuma's
/// metrics. The spec doesn't give the data's shape; it's <c>{"monitors": [{name, type, status, statusText, latency}],
/// "options": {...}}</c> (see <see cref="UptimeKumaCard.Compat"/>).
/// </summary>
internal static class UptimeKumaCompat
{
    /// <summary>The message for both an answer that isn't readable metrics (409) and no answer (500), as Speedtest has it.</summary>
    public const string ConnectionError = "Uptime Kuma connection error";

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/homepage/kuma/data", (Delegate)GetDataAsync).WithWidgetErrors(UptimeKumaWidget.TypeId);

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, UptimeKumaWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach Uptime Kuma: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, reading) = await UptimeKumaFeed.LoadSavedAsync(context!.Services, http.RequestAborted);
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(UptimeKumaCard.Compat(reading, settings)),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }
}
