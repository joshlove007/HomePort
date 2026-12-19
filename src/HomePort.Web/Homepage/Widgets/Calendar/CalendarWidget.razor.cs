using HomePort.Integrations;
using HomePort.Web.Homepage.Widgets.Arr;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>
/// The calendar card (docs/spec/homepage.md items 7 and 8): what Sonarr, Radarr and Lidarr have coming up and the
/// admin's iCal feeds, merged, in the window and views of the <c>homepage.calendar</c> settings.
/// </summary>
public sealed partial class CalendarWidget
{
    public const string TypeId = "calendar";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context) =>
        CalendarCard.Build(await CalendarSource.LoadAsync(context));

    public override Task<string?> MissingSettingAsync(HomepageWidgetContext context) => CalendarSource.MissingSettingAsync(context);

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(IcalSource.ClientName);
        builder.Services.TryAddSingleton<IcalFeedCache>();
        builder.Services.TryAddSingleton<ArrFeed>();
    }

    public override void MapCompat(RouteGroupBuilder api) => CalendarCompat.Map(api);
}
