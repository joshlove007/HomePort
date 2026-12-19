using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.OpenMeteo;

namespace HomePort.Web.Homepage.Widgets.Weather;

/// <summary>
/// What Open-Meteo said for the saved location, shared by every viewer (<see cref="UpstreamCache{T}"/>). A block that
/// wasn't asked for is null with <see cref="UpstreamOutcome.Ok"/>; one that failed is null with its outcome.
/// </summary>
internal sealed record WeatherReading(UpstreamOutcome ForecastOutcome, WeatherForecast? Forecast, UpstreamOutcome AirOutcome, AirQuality? Air);

/// <summary>Reads the weather and air quality with the saved settings, and geocodes place names.</summary>
internal static partial class WeatherFeed
{
    public const string ClientName = "openmeteo";

    /// <summary>Open-Meteo's models update every 15 minutes to an hour; one reading per 10 minutes keeps far inside its free limits.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromMinutes(1);

    public const int MaxPlaceNameLength = 100;

    /// <summary>The saved settings, read in one snapshot (<see cref="SettingsSnapshot"/>).</summary>
    public static Task<WeatherSettings> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(),
            () => services.GetRequiredService<SettingsStore>().GetAsync<WeatherSettings>(WeatherSettings.Section, cancellationToken), cancellationToken);

    public static Task<WeatherSettings> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The reading for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(WeatherSettings Settings, WeatherReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var settings = await ReadSavedAsync(context);
        if (settings.LatitudeValue is not { } latitude || settings.LongitudeValue is not { } longitude)
        {
            return (settings, new WeatherReading(UpstreamOutcome.Unreachable, null, UpstreamOutcome.Unreachable, null));
        }

        var services = context.Services;
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WeatherFeed));
        var key = string.Join('|', latitude.ToString("R", CultureInfo.InvariantCulture), longitude.ToString("R", CultureInfo.InvariantCulture),
            settings.Metric, settings.WeatherEnabled, settings.AirQualityEnabled || settings.PollenEnabled);
        var reading = await services.GetRequiredService<UpstreamCache<WeatherReading>>().GetAsync(
            key,
            token => FetchAsync(clients, settings, latitude, longitude, logger, token),
            exception => Failed(logger, exception),
            result => result.ForecastOutcome == UpstreamOutcome.Ok && result.AirOutcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            context.Aborted);
        return (settings, reading);
    }

    /// <summary>The blocks <paramref name="settings"/> asks for, read at the same time; each one's failure is its own.</summary>
    public static async Task<WeatherReading> FetchAsync(
        IntegrationClients clients, WeatherSettings settings, double latitude, double longitude, ILogger logger, CancellationToken cancellationToken)
    {
        var client = clients.Create<OpenMeteoClient>(ClientName, OpenMeteoClient.Server);
        var forecast = settings.WeatherEnabled
            ? Read(() => client.GetForecastAsync(latitude, longitude, settings.Metric, cancellationToken), logger)
            : Task.FromResult<(UpstreamOutcome, WeatherForecast?)>((UpstreamOutcome.Ok, null));
        var air = settings.AirQualityEnabled || settings.PollenEnabled
            ? Read(() => client.GetAirQualityAsync(latitude, longitude, cancellationToken), logger)
            : Task.FromResult<(UpstreamOutcome, AirQuality?)>((UpstreamOutcome.Ok, null));
        var (forecastOutcome, forecastValue) = await forecast;
        var (airOutcome, airValue) = await air;
        return new WeatherReading(forecastOutcome, forecastValue, airOutcome, airValue);
    }

    /// <summary>Places for a name, uncached. Throws when Open-Meteo can't be reached; null when it didn't answer with places.</summary>
    public static async Task<IReadOnlyList<Place>?> SearchAsync(IServiceProvider services, string name, CancellationToken cancellationToken)
    {
        var client = services.GetRequiredService<IntegrationClients>().Create<OpenMeteoClient>(ClientName, OpenMeteoClient.Server);
        return (await client.SearchAsync(name.Trim(), cancellationToken)).Value;
    }

    private static async Task<(UpstreamOutcome, T?)> Read<T>(Func<Task<OpenMeteoAnswer<T>>> call, ILogger logger)
        where T : class
    {
        try
        {
            var answer = await call();
            return answer.Value is { } value ? (UpstreamOutcome.Ok, value) : (Upstream.Failure(answer.Status), null);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            LogFailed(logger, exception.GetType().Name);
            return (Upstream.OutcomeOf(exception), null);
        }
    }

    private static WeatherReading Failed(ILogger logger, Exception exception)
    {
        LogFailed(logger, exception.GetType().Name);
        var outcome = Upstream.OutcomeOf(exception);
        return new WeatherReading(outcome, null, outcome, null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Open-Meteo couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
