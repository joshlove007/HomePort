using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.OpenMeteo;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Weather;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

public sealed class WeatherWidgetTests : IDisposable
{
    private const string DataPath = "/api/v2/homepage/weather/data";
    private const string CoordinatesPath = "/api/v2/homepage/weather/coordinates";
    private const string Type = WeatherWidget.TypeId;

    // Open-Meteo's answers as its documentation shows them, for a made-up place.
    private const string Forecast = """
        {"latitude": 30.25, "longitude": -97.75, "current": {"time": "2026-12-19T05:15", "temperature_2m": 38.7, "relative_humidity_2m": 86,
         "apparent_temperature": 33.1, "is_day": 0, "precipitation": 0.0, "weather_code": 3, "wind_speed_10m": 5.2},
         "daily": {"time": ["2026-12-19", "2026-12-20", "2026-12-21"], "weather_code": [61, 80, 45], "temperature_2m_max": [45.0, 44.0, 40.6],
         "temperature_2m_min": [37.6, 39.5, 36.5], "precipitation_probability_max": [48, 93, 0]}}
        """;

    private const string Air = """
        {"current": {"time": "2026-12-19T05:00", "us_aqi": 73, "european_aqi": 41, "pm2_5": 16.7, "pm10": 19.8, "ozone": 11.0, "nitrogen_dioxide": 20.3,
         "alder_pollen": null, "birch_pollen": 12.0, "grass_pollen": 0.0, "mugwort_pollen": null, "olive_pollen": null, "ragweed_pollen": null}}
        """;

    private const string Places = """
        {"results": [{"id": 1, "name": "Testville", "latitude": 30.26715, "longitude": -97.74306, "country": "Exampleland", "admin1": "North"},
                     {"id": 2, "name": "Broken", "latitude": 900}]}
        """;

    private readonly MonitorTestApp _app = new(WeatherFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public WeatherWidgetTests()
    {
        _app.Upstream.Respond = request => request.RequestUri!.Host switch
        {
            "api.open-meteo.com" => FakeUpstream.Json(Forecast),
            "air-quality-api.open-meteo.com" => FakeUpstream.Json(Air),
            "geocoding-api.open-meteo.com" => FakeUpstream.Json(Places),
            _ => FakeUpstream.Status(HttpStatusCode.NotFound),
        };
        _app.Configure = services => services.AddSingleton(new UpstreamCache<WeatherReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private static WeatherSettings Settings(Action<WeatherSettings>? change = null)
    {
        var settings = new WeatherSettings { Latitude = "30.25", Longitude = "-97.75", PollenEnabled = true };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(WeatherSettings? settings = null, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(WeatherSettings.Section, settings ?? Settings());
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_open_meteo()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, DataPath)).AssertError(HttpStatusCode.Conflict, "homepageWeatherAndAirEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Longitude = "200"), groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.PostAsync(user, CoordinatesPath, new { name = "Testville" })).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, DataPath)).AssertError(HttpStatusCode.UnprocessableEntity, "homepageWeatherAndAirLongitude was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_weather_air_and_pollen_in_imperial_units_and_credits_open_meteo()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        var weather = data.GetProperty("weather");
        Assert.Equal(("39", "°F", "Overcast", "Feels like 33°F"), (weather.GetProperty("temperature").GetString(), weather.GetProperty("unit").GetString(),
            weather.GetProperty("condition").GetString(), weather.GetProperty("feelsLike").GetString()));
        Assert.Equal("Humidity 86% · Wind 5 mph", weather.GetProperty("details").GetString());
        var days = weather.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal(["Today", "Sun", "Mon"], days.Select(d => d.GetProperty("day").GetString()));
        Assert.Equal(("Light rain", "45°", "38°", "48%"), (days[0].GetProperty("condition").GetString(), days[0].GetProperty("high").GetString(),
            days[0].GetProperty("low").GetString(), days[0].GetProperty("rain").GetString()));
        var air = data.GetProperty("air");
        Assert.Equal(("73", "US AQI", "Moderate", true), (air.GetProperty("index").GetString(), air.GetProperty("scale").GetString(),
            air.GetProperty("category").GetString(), air.GetProperty("moderate").GetBoolean()));
        var pollen = data.GetProperty("pollen").GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Birch", "Grass"], pollen.Select(p => p.GetProperty("name").GetString()));
        Assert.Equal("Moderate", pollen[0].GetProperty("level").GetString());
        Assert.Equal(WeatherCard.Attribution, data.GetProperty("attribution").GetString());

        var forecast = Assert.Single(_app.Upstream.Requests, r => r.RequestUri!.Host == "api.open-meteo.com").RequestUri!.Query;
        Assert.Contains("latitude=30.25&longitude=-97.75", forecast, StringComparison.Ordinal);
        Assert.Contains("temperature_unit=fahrenheit", forecast, StringComparison.Ordinal);
        Assert.Single(_app.Upstream.Requests, r => r.RequestUri!.Host == "air-quality-api.open-meteo.com");
    }

    [Fact]
    public async Task Metric_uses_celsius_and_the_european_index_and_off_blocks_are_not_fetched()
    {
        await SetUpAsync(Settings(s => { s.Units = "metric"; s.AirQualityEnabled = false; s.PollenEnabled = false; }));
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);

        Assert.Equal("°C", data.GetProperty("weather").GetProperty("unit").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("air").ValueKind);
        var request = Assert.Single(_app.Upstream.Requests);
        Assert.DoesNotContain("fahrenheit", request.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Equal(("Fair", 0), WeatherCard.European(30));
    }

    [Fact]
    public async Task One_block_failing_still_shows_the_other_and_all_failing_is_502()
    {
        _app.Upstream.Respond = request => request.RequestUri!.Host == "api.open-meteo.com"
            ? FakeUpstream.Json(Forecast)
            : FakeUpstream.Status(HttpStatusCode.ServiceUnavailable);
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, DataPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Air quality couldn't be loaded right now.", data.GetProperty("problem").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("air").ValueKind);
        Assert.False(data.TryGetProperty("failure", out _));
        compat.AssertSuccess(null);
        Assert.Equal(38.7, compat.Data.GetProperty("weather").GetProperty("current").GetProperty("temperature").GetDouble());
        Assert.Equal(JsonValueKind.Null, compat.Data.GetProperty("airQuality").ValueKind);
    }

    [Fact]
    public async Task Open_meteo_down_gives_502_and_500_without_leaking_the_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        (await CompatCalls.GetAsync(user, DataPath)).AssertError(HttpStatusCode.InternalServerError, WeatherCompat.ConnectionError);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        _app.AssertNotLogged();
    }

    [Fact]
    public async Task A_card_with_nothing_switched_on_says_its_settings_need_a_look()
    {
        await SetUpAsync(Settings(s => { s.WeatherEnabled = false; s.AirQualityEnabled = false; s.PollenEnabled = false; }));
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body);

        Assert.Equal(HomepageCardFailure.Settings, data.GetProperty("failure").GetString());
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_geocoder_answers_places_and_needs_a_name()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var places = await CompatCalls.PostAsync(user, CoordinatesPath, new { name = "Testville" });
        var missing = await CompatCalls.PostAsync(user, CoordinatesPath, new { name = " " });

        places.AssertSuccess(null);
        var place = Assert.Single(places.Data.EnumerateArray());
        Assert.Equal(("Testville", "North", "Exampleland", 30.26715), (place.GetProperty("name").GetString(), place.GetProperty("region").GetString(),
            place.GetProperty("country").GetString(), place.GetProperty("latitude").GetDouble()));
        Assert.Contains("name=Testville", Assert.Single(_app.Upstream.Requests).RequestUri!.Query, StringComparison.Ordinal);
        missing.AssertError(HttpStatusCode.UnprocessableEntity, WeatherCompat.MissingName);
    }

    [Fact]
    public async Task Saving_normalizes_coordinates_and_refuses_ones_out_of_range()
    {
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.NotNull(await WeatherAdmin.SaveAsync(db, store, TimeProvider.System, coAdmin, Settings(s => s.Latitude = "91"), Cancel));
        Assert.Null(await WeatherAdmin.SaveAsync(db, store, TimeProvider.System, coAdmin, Settings(s => { s.Latitude = " 51,50720 "; s.Units = "METRIC"; }), Cancel));

        var saved = await store.GetAsync<WeatherSettings>(WeatherSettings.Section, Cancel);
        Assert.Equal(("51.5072", "metric"), (saved.Latitude, saved.Units));
        var (found, _) = await WeatherAdmin.FindAsync(services, "Testville", Cancel);
        Assert.Equal("Testville", Assert.Single(found).Name);
    }
}
