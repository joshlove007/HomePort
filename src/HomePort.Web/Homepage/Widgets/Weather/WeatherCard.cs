using System.Globalization;
using HomePort.Integrations.OpenMeteo;

namespace HomePort.Web.Homepage.Widgets.Weather;

/// <summary>The card's JSON and the compat route's data, in words and the saved units.</summary>
internal static class WeatherCard
{
    public const string Attribution = "Weather data by Open-Meteo.com";

    public const string AttributionUrl = "https://open-meteo.com/";

    /// <summary>
    /// The card. When every block it asked for failed it throws, so the card shows "couldn't be reached" (502); when only
    /// one did, the other shows with a note.
    /// </summary>
    public static object Build(WeatherReading reading, WeatherSettings settings)
    {
        var wantsAir = settings.AirQualityEnabled || settings.PollenEnabled;
        if (!settings.WeatherEnabled && !wantsAir)
        {
            return new { failure = HomepageCardFailure.Settings, problem = "Choose what the card shows on its settings page." };
        }

        var forecastFailed = settings.WeatherEnabled && reading.Forecast is null;
        var airFailed = wantsAir && reading.Air is null;
        if ((forecastFailed || !settings.WeatherEnabled) && (airFailed || !wantsAir))
        {
            throw new HttpRequestException("Open-Meteo didn't return the weather.");
        }

        return new
        {
            title = settings.Header.Trim().Length > 0 ? settings.Header.Trim() : null,
            showTitle = settings.HeaderToggle && settings.Header.Trim().Length > 0,
            weather = settings.WeatherEnabled && reading.Forecast is { } forecast ? Weather(forecast, settings.Metric) : null,
            air = settings.AirQualityEnabled && reading.Air is { } air ? Air(air, settings.Metric) : null,
            pollen = settings.PollenEnabled && reading.Air is { } pollen ? Pollen(pollen) : null,
            problem = forecastFailed ? "The weather couldn't be loaded right now." : airFailed ? "Air quality couldn't be loaded right now." : null,
            attribution = Attribution,
            attributionUrl = AttributionUrl,
        };
    }

    /// <summary>The compat route's <c>data</c>: the values as numbers in the saved units, and the display options.</summary>
    public static object Compat(WeatherReading reading, WeatherSettings settings) => new
    {
        weather = settings.WeatherEnabled && reading.Forecast is { } forecast
            ? new
            {
                current = new
                {
                    temperature = forecast.Now.Temperature,
                    apparentTemperature = forecast.Now.FeelsLike,
                    humidity = forecast.Now.Humidity,
                    windSpeed = forecast.Now.WindSpeed,
                    precipitation = forecast.Now.Precipitation,
                    weatherCode = forecast.Now.WeatherCode,
                    condition = Condition(forecast.Now.WeatherCode),
                    isDay = forecast.Now.IsDay,
                },
                daily = forecast.Days.Select(day => new
                {
                    date = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    weatherCode = day.WeatherCode,
                    condition = Condition(day.WeatherCode),
                    temperatureMax = day.High,
                    temperatureMin = day.Low,
                    precipitationProbability = day.RainChance,
                }).ToList(),
                units = new { temperature = settings.Metric ? "°C" : "°F", windSpeed = settings.Metric ? "km/h" : "mph", precipitation = settings.Metric ? "mm" : "in" },
            }
            : null,
        airQuality = settings.AirQualityEnabled && reading.Air is { } air
            ? new { usAqi = air.UsAqi, europeanAqi = air.EuropeanAqi, pm2_5 = air.Pm25, pm10 = air.Pm10, ozone = air.Ozone, nitrogenDioxide = air.NitrogenDioxide }
            : null,
        pollen = settings.PollenEnabled && reading.Air is { } pollen ? pollen.Pollen.ToDictionary(p => p.Kind, p => p.Value) : null,
        options = new
        {
            units = settings.Metric ? "metric" : "imperial",
            title = settings.Header,
            titleToggle = settings.HeaderToggle,
            weather = settings.WeatherEnabled,
            airQuality = settings.AirQualityEnabled,
            pollen = settings.PollenEnabled,
        },
        source = "Open-Meteo.com (CC BY 4.0)",
    };

    private static object Weather(WeatherForecast forecast, bool metric)
    {
        var unit = metric ? "°C" : "°F";
        var now = forecast.Now;
        var details = new List<string>();
        if (now.Humidity is { } humidity)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"Humidity {humidity}%"));
        }

        if (now.WindSpeed is { } wind)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"Wind {Math.Round(wind):0} {(metric ? "km/h" : "mph")}"));
        }

        if (now.Precipitation is > 0 and var rain)
        {
            details.Add(metric ? string.Create(CultureInfo.InvariantCulture, $"Rain {rain:0.#} mm") : string.Create(CultureInfo.InvariantCulture, $"Rain {rain:0.##} in"));
        }

        var today = forecast.Days.Count > 0 ? forecast.Days[0].Date : (DateOnly?)null;
        return new
        {
            temperature = Degrees(now.Temperature),
            unit,
            condition = Condition(now.WeatherCode),
            feelsLike = now.FeelsLike is { } feels ? $"Feels like {Degrees(feels)}{unit}" : null,
            details = string.Join(" · ", details),
            days = forecast.Days.Select(day => new
            {
                day = day.Date == today ? "Today" : day.Date.ToString("ddd", CultureInfo.InvariantCulture),
                condition = ShortCondition(day.WeatherCode),
                high = $"{Degrees(day.High) ?? "–"}°",
                low = $"{Degrees(day.Low) ?? "–"}°",
                rain = day.RainChance is > 0 and var chance ? string.Create(CultureInfo.InvariantCulture, $"{chance}%") : string.Empty,
                label = $"{(day.Date == today ? "Today" : day.Date.ToString("dddd", CultureInfo.InvariantCulture))}: {Condition(day.WeatherCode)}, " +
                        $"high {Degrees(day.High)}{unit}, low {Degrees(day.Low)}{unit}" + (day.RainChance is > 0 ? string.Create(CultureInfo.InvariantCulture, $", {day.RainChance}% chance of rain") : string.Empty),
            }).ToList(),
        };
    }

    private static object? Air(AirQuality air, bool metric)
    {
        // Imperial installs read the US index, metric ones the European index, as each region's forecasts do.
        var index = metric ? air.EuropeanAqi : air.UsAqi;
        if (index is null)
        {
            return null;
        }

        var (category, level) = metric ? European(index.Value) : UnitedStates(index.Value);
        var details = new List<string>();
        Add(details, "PM2.5", air.Pm25);
        Add(details, "PM10", air.Pm10);
        Add(details, "Ozone", air.Ozone);
        return new
        {
            index = index.Value.ToString(CultureInfo.InvariantCulture),
            scale = metric ? "European AQI" : "US AQI",
            category,
            good = level == 0,
            moderate = level == 1,
            poor = level == 2,
            details = string.Join(" · ", details),
        };
    }

    private static object Pollen(AirQuality air) => new
    {
        none = air.Pollen.Count == 0,
        items = air.Pollen.Select(p => new
        {
            name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(p.Kind),
            level = PollenLevel(p.Value),
            value = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(p.Value):0} grains/m³"),
        }).ToList(),
    };

    private static void Add(List<string> details, string name, double? value)
    {
        if (value is { } number)
        {
            details.Add($"{name} {number.ToString("0.#", CultureInfo.InvariantCulture)} µg/m³");
        }
    }

    internal static (string Category, int Level) UnitedStates(int aqi) => aqi switch
    {
        <= 50 => ("Good", 0),
        <= 100 => ("Moderate", 1),
        <= 150 => ("Unhealthy for sensitive groups", 2),
        <= 200 => ("Unhealthy", 2),
        <= 300 => ("Very unhealthy", 2),
        _ => ("Hazardous", 2),
    };

    internal static (string Category, int Level) European(int aqi) => aqi switch
    {
        <= 20 => ("Good", 0),
        <= 40 => ("Fair", 0),
        <= 60 => ("Moderate", 1),
        <= 80 => ("Poor", 2),
        <= 100 => ("Very poor", 2),
        _ => ("Extremely poor", 2),
    };

    internal static string PollenLevel(double grains) => grains switch
    {
        < 1 => "None",
        < 10 => "Low",
        < 50 => "Moderate",
        < 200 => "High",
        _ => "Very high",
    };

    /// <summary>The WMO weather interpretation codes Open-Meteo documents, in words.</summary>
    internal static string Condition(int? code) => code switch
    {
        0 => "Clear",
        1 => "Mainly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 => "Light rain",
        63 => "Rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 => "Light snow",
        73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 or 82 => "Rain showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        96 or 99 => "Thunderstorm with hail",
        _ => "Unknown",
    };

    /// <summary>A forecast tile's few words; the tile's title has <see cref="Condition"/> in full.</summary>
    internal static string ShortCondition(int? code) => code switch
    {
        3 => "Cloudy",
        56 or 57 => "Icy drizzle",
        66 or 67 => "Icy rain",
        80 or 81 or 82 => "Showers",
        95 => "Storms",
        96 or 99 => "Hail",
        _ => Condition(code),
    };

    private static string? Degrees(double? value) => value is { } number ? Math.Round(number).ToString("0", CultureInfo.InvariantCulture) : null;

}
