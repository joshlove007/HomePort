using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// The Organizr calendar routes (docs/spec/api/index.md): <c>GET /api/v2/homepage/calendar</c>, everything the calendar
/// item merges, and <c>GET /api/v2/homepage/ical/calendar</c>, the iCal feeds alone. Both run the calendar item's gate
/// (<c>homepageCalendarEnabled</c>, <c>homepageCalendarAuth</c>); the iCal route also needs a feed
/// (422 <c>"calendariCal was not supplied"</c>). The spec doesn't give the payload, so <c>data</c> is a list of
/// <see cref="Arr.CalendarEvent"/>s sorted by start, the same shape as <c>/homepage/&lt;app&gt;/calendar</c>; iCal events
/// have <c>source</c> <c>ical</c>, <c>kind</c> <c>event</c> and, when they last, an exclusive <c>end</c>.
/// </summary>
internal static class CalendarCompat
{
    public const string ConnectionError = "Calendar connection error";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/calendar", (Delegate)GetAllAsync).WithWidgetErrors(CalendarWidget.TypeId);
        api.MapGet("/homepage/ical/calendar", (Delegate)GetIcalAsync).WithWidgetErrors(CalendarWidget.TypeId);
    }

    internal static Task<IResult> GetAllAsync(HttpContext http) => GetAsync(http, icalOnly: false);

    internal static Task<IResult> GetIcalAsync(HttpContext http) => GetAsync(http, icalOnly: true);

    private static async Task<IResult> GetAsync(HttpContext http, bool icalOnly)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, CalendarWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (icalOnly && (await CalendarSource.ReadSavedAsync(context!)).Feeds().Count == 0)
        {
            return OrganizrResponse.Error($"{CalendarSource.IcalKey} was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        // Each call can reach the apps and feeds: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var result = await CalendarSource.LoadAsync(context!, includeApps: !icalOnly);
        return result.AnyOk
            ? OrganizrResponse.Success(result.Events)
            : OrganizrResponse.Error(ConnectionError, result.Failure == CalendarOutcome.Unreachable ? StatusCodes.Status500InternalServerError : StatusCodes.Status409Conflict);
    }
}
