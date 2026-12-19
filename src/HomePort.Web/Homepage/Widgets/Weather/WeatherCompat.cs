using HomePort.Integrations.OpenMeteo;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Weather;

/// <summary>
/// The Weather &amp; Air compat routes (docs/spec/api/index.md): <c>GET /api/v2/homepage/weather/data</c> and
/// <c>POST /api/v2/homepage/weather/coordinates</c>, both behind the item gate. The spec gives neither shape. The data is
/// Open-Meteo's values in the saved units (see <see cref="WeatherCard.Compat"/>); the geocoder takes the place in
/// <c>name</c> (or <c>location</c>) and answers a list of <c>{name, region, country, latitude, longitude}</c>.
/// </summary>
internal static class WeatherCompat
{
    /// <summary>The message for both an answer that isn't readable (409) and no answer (500).</summary>
    public const string ConnectionError = "Weather connection error";

    public const string MissingName = "Location name is not defined";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/weather/data", (Delegate)GetDataAsync).WithWidgetErrors(WeatherWidget.TypeId);
        api.MapPost("/homepage/weather/coordinates", (Delegate)CoordinatesAsync).WithWidgetErrors(WeatherWidget.TypeId);
    }

    internal static async Task<IResult> GetDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, WeatherWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, reading) = await WeatherFeed.LoadSavedAsync(context!);
        var outcomes = new List<UpstreamOutcome>();
        if (settings.WeatherEnabled)
        {
            outcomes.Add(reading.ForecastOutcome);
        }

        if (settings.AirQualityEnabled || settings.PollenEnabled)
        {
            outcomes.Add(reading.AirOutcome);
        }

        // Some data is still data; only when everything asked for failed is it an error.
        return outcomes.Count == 0 || outcomes.Contains(UpstreamOutcome.Ok) ? OrganizrResponse.Success(WeatherCard.Compat(reading, settings))
            : outcomes.All(outcome => outcome == UpstreamOutcome.Unreachable) ? OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError)
            : OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict);
    }

    internal static async Task<IResult> CoordinatesAsync(HttpContext http)
    {
        var (_, failure) = await HomepageGate.CheckCompatAsync(http, WeatherWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var body = await CompatRequest.ReadAsync(http, http.RequestAborted);
        var name = (body.GetValueOrDefault("name") ?? body.GetValueOrDefault("location"))?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > WeatherFeed.MaxPlaceNameLength)
        {
            return OrganizrResponse.Error(MissingName, StatusCodes.Status422UnprocessableEntity);
        }

        IReadOnlyList<Place>? places;
        try
        {
            places = await WeatherFeed.SearchAsync(http.RequestServices, name, http.RequestAborted);
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, http))
        {
            return OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError);
        }

        return places is null
            ? OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict)
            : OrganizrResponse.Success(places.Select(Place).ToList());
    }

    internal static object Place(Place place) => new
    {
        name = place.Name,
        region = place.Region,
        country = place.Country,
        latitude = place.Latitude,
        longitude = place.Longitude,
    };
}
