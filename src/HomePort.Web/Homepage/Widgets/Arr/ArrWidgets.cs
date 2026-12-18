using HomePort.Integrations;
using HomePort.Integrations.Arr;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// The upcoming card of an *arr app (<c>SonarrWidget</c>, <c>RadarrWidget</c>, <c>LidarrWidget</c>): what its calendar
/// has from today to the end of the window. Its gate is Organizr's <c>homepage&lt;App&gt;Enabled</c> and
/// <c>homepage&lt;App&gt;Auth</c>, which also guard <c>/api/v2/homepage/&lt;app&gt;/calendar</c>.
/// </summary>
public abstract class ArrCalendarWidget : HomepageWidgetComponent
{
    public abstract ArrApp App { get; }

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (saved, failure) = await ArrSource.ReadGatedAsync(context, App);
        if (failure is not null)
        {
            throw HomepageGateSnapshot.Changed();
        }

        var (window, result) = await ArrSource.CalendarAsync(context.Services, App, saved, context.Aborted);
        return ArrCards.Calendar(App, window, result);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var saved = await ArrSource.ReadSavedAsync(context.Services, App, context.Aborted);
        return ArrSource.MissingSetting(App, saved.Settings, saved.Token);
    }

    /// <summary>The app's client and the shared cache; the queue widget of the same app relies on them too.</summary>
    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(App.ClientName);
        builder.Services.TryAddSingleton<ArrFeed>();
    }

    public override void MapCompat(RouteGroupBuilder api) => ArrCompat.MapCalendar(api, App);
}

/// <summary>
/// The download queue card of an *arr app. Sonarr's and Radarr's are Organizr's <c>SonarrQueue</c> and
/// <c>RadarrQueue</c> items, which also guard <c>/api/v2/homepage/&lt;app&gt;/queue</c>; Lidarr's is HomePort's own.
/// </summary>
public abstract class ArrQueueWidget : HomepageWidgetComponent
{
    public abstract ArrApp App { get; }

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (saved, failure) = await ArrSource.ReadGatedAsync(context, App);
        return failure is null
            ? ArrCards.Queue(App, await ArrSource.QueueAsync(context.Services, App, saved, context.Aborted))
            : throw HomepageGateSnapshot.Changed();
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var saved = await ArrSource.ReadSavedAsync(context.Services, App, context.Aborted);
        return ArrSource.MissingSetting(App, saved.Settings, saved.Token);
    }

    public override void MapCompat(RouteGroupBuilder api)
    {
        // Organizr has no Lidarr queue route; its unmatched-route answer stays.
        if (App.Kind != ArrKind.Lidarr)
        {
            ArrCompat.MapQueue(api, App);
        }
    }
}
