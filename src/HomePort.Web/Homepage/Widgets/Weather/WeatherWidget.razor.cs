using HomePort.Integrations;
using HomePort.Integrations.OpenMeteo;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Weather;

/// <summary>
/// The Weather &amp; Air card (docs/spec/homepage.md, item 39): current weather and a short forecast, air quality and
/// pollen for the saved coordinates. Organizr used BreezoMeter and Mapbox with vendor keys; BreezoMeter's API is gone,
/// so HomePort reads Open-Meteo's free, keyless APIs instead (non-commercial use, data under CC BY 4.0, credited on the card).
/// </summary>
public sealed partial class WeatherWidget
{
    public const string TypeId = "weather";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await WeatherFeed.LoadSavedAsync(context);
        return WeatherCard.Build(reading, settings);
    }

    /// <summary>Organizr's not_empty: both coordinates, as numbers in range.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var settings = await WeatherFeed.ReadSavedAsync(context);
        return settings.LatitudeValue is null ? "homepageWeatherAndAirLatitude"
            : settings.LongitudeValue is null ? "homepageWeatherAndAirLongitude"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(WeatherFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<WeatherReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => WeatherCompat.Map(api);
}
