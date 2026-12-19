using System.Globalization;
using System.Net;
using System.Text.Json;

namespace HomePort.Integrations.OpenMeteo;

/// <summary>The current conditions. <see cref="WeatherCode"/> is a WMO weather interpretation code.</summary>
public sealed record WeatherNow(double? Temperature, double? FeelsLike, int? Humidity, double? WindSpeed, double? Precipitation, int? WeatherCode, bool IsDay);

/// <summary>One day of the forecast; <see cref="Date"/> is the location's own date.</summary>
public sealed record WeatherDay(DateOnly Date, int? WeatherCode, double? High, double? Low, int? RainChance);

public sealed record WeatherForecast(WeatherNow Now, IReadOnlyList<WeatherDay> Days);

/// <summary>A pollen reading in grains per cubic metre, for the pollen kinds Open-Meteo reported at all.</summary>
public sealed record PollenCount(string Kind, double Value);

/// <summary>Current air quality: both indices, the main pollutants in µg/m³, and pollen (empty outside Europe).</summary>
public sealed record AirQuality(int? UsAqi, int? EuropeanAqi, double? Pm25, double? Pm10, double? Ozone, double? NitrogenDioxide, IReadOnlyList<PollenCount> Pollen);

/// <summary>A geocoding match.</summary>
public sealed record Place(string Name, string? Region, string? Country, double Latitude, double Longitude);

/// <summary>What Open-Meteo answered: the status, and the value when it was a readable 2xx answer.</summary>
public sealed record OpenMeteoAnswer<T>(HttpStatusCode Status, T? Value)
    where T : class;

/// <summary>
/// Open-Meteo's free, keyless APIs, from their public documentation (open-meteo.com/en/docs): the forecast API
/// (<c>current</c> and <c>daily</c> variables), the air quality API (CAMS; pollen only covers Europe, in season) and the
/// geocoding API. The free tier is for non-commercial use, under 10,000 calls a day, and the data is CC BY 4.0, so the
/// card credits Open-Meteo. Only coordinates and a place name are sent; no key, nothing about the viewer.
/// </summary>
public sealed class OpenMeteoClient(HttpClient http)
{
    public const string ForecastUrl = "https://api.open-meteo.com/v1/forecast";

    public const string AirQualityUrl = "https://air-quality-api.open-meteo.com/v1/air-quality";

    public const string GeocodingUrl = "https://geocoding-api.open-meteo.com/v1/search";

    public const int MaxResponseBytes = 512 * 1024;

    public const int ForecastDays = 5;

    public const int MaxPlaces = 10;

    /// <summary>The pollen kinds Open-Meteo reports, as its variable names (<c>&lt;kind&gt;_pollen</c>).</summary>
    public static readonly IReadOnlyList<string> PollenKinds = ["alder", "birch", "grass", "mugwort", "olive", "ragweed"];

    /// <summary>The server every call starts from; the calls name their host in full.</summary>
    public static IntegrationServer Server { get; } = IntegrationServer.Create("https://api.open-meteo.com")!;

    /// <summary>
    /// The current weather and the next days. Throws <see cref="HttpRequestException"/> when Open-Meteo can't be reached
    /// and <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<OpenMeteoAnswer<WeatherForecast>> GetForecastAsync(double latitude, double longitude, bool metric, CancellationToken cancellationToken)
    {
        var units = metric ? string.Empty : "&temperature_unit=fahrenheit&wind_speed_unit=mph&precipitation_unit=inch";
        var url = $"{ForecastUrl}?latitude={Number(latitude)}&longitude={Number(longitude)}" +
                  "&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,precipitation,weather_code,wind_speed_10m" +
                  $"&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max&forecast_days={ForecastDays}&timezone=auto{units}";
        var answer = await GetAsync(url, cancellationToken);
        return new(answer.Status, answer.Body is null ? null : ParseForecast(answer.Body));
    }

    /// <summary>Current air quality and pollen. Throws like <see cref="GetForecastAsync"/>.</summary>
    public async Task<OpenMeteoAnswer<AirQuality>> GetAirQualityAsync(double latitude, double longitude, CancellationToken cancellationToken)
    {
        var url = $"{AirQualityUrl}?latitude={Number(latitude)}&longitude={Number(longitude)}" +
                  "&current=us_aqi,european_aqi,pm2_5,pm10,ozone,nitrogen_dioxide," + string.Join(',', PollenKinds.Select(kind => kind + "_pollen")) +
                  "&timezone=auto";
        var answer = await GetAsync(url, cancellationToken);
        return new(answer.Status, answer.Body is null ? null : ParseAirQuality(answer.Body));
    }

    /// <summary>Places matching <paramref name="name"/> (a town, city or postcode). Throws like <see cref="GetForecastAsync"/>.</summary>
    public async Task<OpenMeteoAnswer<IReadOnlyList<Place>>> SearchAsync(string name, CancellationToken cancellationToken)
    {
        var url = $"{GeocodingUrl}?name={Uri.EscapeDataString(name)}&count={MaxPlaces}&language=en&format=json";
        var answer = await GetAsync(url, cancellationToken);
        return new(answer.Status, answer.Body is null ? null : ParsePlaces(answer.Body));
    }

    private async Task<CappedAnswer> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Absolute));
        request.Headers.Accept.ParseAdd("application/json");
        return await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }

    internal static WeatherForecast? ParseForecast(byte[] body) => Read(body, root =>
    {
        if (!root.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var now = new WeatherNow(
            Double(current, "temperature_2m"), Double(current, "apparent_temperature"), Int(current, "relative_humidity_2m"),
            Double(current, "wind_speed_10m"), Double(current, "precipitation"), Int(current, "weather_code"), Int(current, "is_day") != 0);
        var days = new List<WeatherDay>();
        if (root.TryGetProperty("daily", out var daily) && daily.ValueKind == JsonValueKind.Object &&
            daily.TryGetProperty("time", out var times) && times.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var time in times.EnumerateArray().Take(ForecastDays))
            {
                if (time.ValueKind == JsonValueKind.String &&
                    DateOnly.TryParseExact(time.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    days.Add(new WeatherDay(date, IntAt(daily, "weather_code", index), DoubleAt(daily, "temperature_2m_max", index),
                        DoubleAt(daily, "temperature_2m_min", index), IntAt(daily, "precipitation_probability_max", index)));
                }

                index++;
            }
        }

        return new WeatherForecast(now, days);
    });

    internal static AirQuality? ParseAirQuality(byte[] body) => Read(body, root =>
    {
        if (!root.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var pollen = PollenKinds
            .Select(kind => (Kind: kind, Value: Double(current, kind + "_pollen")))
            .Where(reading => reading.Value is >= 0)
            .Select(reading => new PollenCount(reading.Kind, reading.Value!.Value))
            .ToList();
        return new AirQuality(Int(current, "us_aqi"), Int(current, "european_aqi"), Double(current, "pm2_5"), Double(current, "pm10"),
            Double(current, "ozone"), Double(current, "nitrogen_dioxide"), pollen);
    });

    internal static IReadOnlyList<Place>? ParsePlaces(byte[] body) => Read<IReadOnlyList<Place>>(body, root =>
    {
        // No match is an answer without "results".
        if (!root.TryGetProperty("results", out var results))
        {
            return [];
        }

        if (results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return [.. results.EnumerateArray()
            .Where(place => place.ValueKind == JsonValueKind.Object)
            .Select(place => (Name: Text(place, "name"), Latitude: Double(place, "latitude"), Longitude: Double(place, "longitude"), Place: place))
            .Where(found => found.Name is not null && found.Latitude is >= -90 and <= 90 && found.Longitude is >= -180 and <= 180)
            .Take(MaxPlaces)
            .Select(found => new Place(found.Name!, Text(found.Place, "admin1"), Text(found.Place, "country"), found.Latitude!.Value, found.Longitude!.Value))];
    });

    private static T? Read<T>(byte[] body, Func<JsonElement, T?> read)
        where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static double? Double(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? AsDouble(value) : null;

    private static int? Int(JsonElement element, string name) => Double(element, name) is { } value ? (int)Math.Round(value) : null;

    private static double? DoubleAt(JsonElement element, string name, int index) =>
        element.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array && index < values.GetArrayLength()
            ? AsDouble(values[index])
            : null;

    private static int? IntAt(JsonElement element, string name, int index) => DoubleAt(element, name, index) is { } value ? (int)Math.Round(value) : null;

    private static double? AsDouble(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && Math.Abs(number) < 1e7 ? number : null;

    private static string? Text(JsonElement element, string name)
    {
        var text = element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
        return string.IsNullOrEmpty(text) ? null : text.Length > 100 ? text[..100] : text;
    }
}
