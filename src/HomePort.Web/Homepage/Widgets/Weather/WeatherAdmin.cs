using System.Globalization;
using HomePort.Data;
using HomePort.Integrations.OpenMeteo;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Weather;

/// <summary>
/// What the Weather &amp; Air settings page does, testable without a browser. Every call goes to Open-Meteo's fixed
/// addresses with nothing secret in it, so co-admins may change all of it.
/// </summary>
internal static class WeatherAdmin
{
    public const int MaxHeaderLength = 100;

    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, TimeProvider time, CurrentUser caller, WeatherSettings submitted, CancellationToken cancellationToken)
    {
        var next = Normalize(submitted);
        if (Validate(next) is { } invalid)
        {
            return invalid;
        }

        await settings.SaveAsync(WeatherSettings.Section, next, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", "Weather & Air settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Places matching what was typed, for the "find coordinates" helper. Never throws.</summary>
    public static async Task<(IReadOnlyList<Place> Places, string? Message)> FindAsync(IServiceProvider services, string? name, CancellationToken cancellationToken)
    {
        var text = name?.Trim() ?? string.Empty;
        if (text.Length is 0 or > WeatherFeed.MaxPlaceNameLength)
        {
            return ([], "Type a town, city or postcode.");
        }

        try
        {
            var places = await WeatherFeed.SearchAsync(services, text, cancellationToken);
            return places switch
            {
                null => ([], "Open-Meteo didn't answer with places. Try again later."),
                [] => ([], "No place by that name. Try a nearby city."),
                _ => (places, null),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ([], "Open-Meteo couldn't be reached. Check HomePort's internet connection.");
        }
    }

    internal static WeatherSettings Normalize(WeatherSettings submitted) => new()
    {
        Latitude = Coordinate(submitted.Latitude),
        Longitude = Coordinate(submitted.Longitude),
        Units = submitted.Metric ? "metric" : "imperial",
        WeatherEnabled = submitted.WeatherEnabled,
        AirQualityEnabled = submitted.AirQualityEnabled,
        PollenEnabled = submitted.PollenEnabled,
        Header = submitted.Header?.Trim() ?? string.Empty,
        HeaderToggle = submitted.HeaderToggle,
        RefreshMs = submitted.RefreshMs,
    };

    internal static AdminError? Validate(WeatherSettings settings)
    {
        if (settings.Latitude.Length > 0 && settings.LatitudeValue is null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The latitude must be a number from -90 to 90, such as 51.5072.");
        }

        if (settings.Longitude.Length > 0 && settings.LongitudeValue is null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The longitude must be a number from -180 to 180, such as -0.1276.");
        }

        if (settings.Header.Length > MaxHeaderLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {MaxHeaderLength} characters.");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>A coordinate as typed, with a decimal comma read as a point; anything unreadable is kept for Validate to name.</summary>
    private static string Coordinate(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        var point = trimmed.Replace(',', '.');
        return WeatherSettings.Degrees(point, 180) is { } value ? value.ToString("0.#####", CultureInfo.InvariantCulture) : trimmed;
    }
}
