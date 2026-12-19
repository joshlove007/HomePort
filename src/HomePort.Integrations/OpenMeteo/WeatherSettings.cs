using System.Globalization;
using System.Text.Json.Serialization;

namespace HomePort.Integrations.OpenMeteo;

/// <summary>
/// The Weather &amp; Air widget's settings, section <c>homepage.weather</c> (names and the Organizr keys they come from
/// are the importer's contract in docs/import.md). Open-Meteo needs no key, so there is no secret.
/// </summary>
public sealed class WeatherSettings
{
    public const string Section = "homepage.weather";

    /// <summary>Decimal degrees as text, as Organizr stores them (<c>homepageWeatherAndAirLatitude</c>).</summary>
    public string Latitude { get; set; } = string.Empty;

    public string Longitude { get; set; } = string.Empty;

    /// <summary><c>imperial</c> (°F, mph, inches, US AQI) or <c>metric</c> (°C, km/h, mm, European AQI).</summary>
    public string Units { get; set; } = "imperial";

    // Organizr's defaults for the three blocks are off; a new HomePort card shows the weather and air quality.
    public bool WeatherEnabled { get; set; } = true;

    public bool AirQualityEnabled { get; set; } = true;

    public bool PollenEnabled { get; set; }

    public string Header { get; set; } = string.Empty;

    public bool HeaderToggle { get; set; }

    public int RefreshMs { get; set; } = 3_600_000;

    [JsonIgnore]
    public bool Metric => string.Equals(Units?.Trim(), "metric", StringComparison.OrdinalIgnoreCase);

    /// <summary>The saved latitude, when it's a number from -90 to 90.</summary>
    [JsonIgnore]
    public double? LatitudeValue => Degrees(Latitude, 90);

    /// <summary>The saved longitude, when it's a number from -180 to 180.</summary>
    [JsonIgnore]
    public double? LongitudeValue => Degrees(Longitude, 180);

    public static double? Degrees(string? text, double limit) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && Math.Abs(value) <= limit
            ? value
            : null;
}
