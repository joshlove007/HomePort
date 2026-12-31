using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Ship;

/// <summary>
/// The SHIP card: the broker's state, active sessions and today's sign-ins and password resets from SHIP's Prometheus
/// metrics (<c>/metrics</c>). HomePort's own widget, not Organizr's: it only exists once an admin switches it on, it
/// shows to Admins until they pick another group, and nothing else in HomePort depends on SHIP.
/// </summary>
public sealed partial class ShipWidget
{
    public const string TypeId = "ship";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await ShipFeed.LoadSavedAsync(context);
        var time = context.Services.GetRequiredService<TimeProvider>();
        var showHints = GroupLevels.Allows(CurrentUser.From(context.Http).GroupId, GroupLevels.CoAdmin);
        var docks = await Dock.DockApps.LoadAsync(context.Services.GetRequiredService<SettingsStore>(), context.Aborted);
        return ShipCard.Build(reading, settings, docks, time.GetUtcNow(), time.LocalTimeZone, showHints);
    }

    /// <summary>Only the URL is required: a request straight from one of SHIP's allowed networks needs no token, and without one the card says SHIP wants it.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        (await ShipFeed.ReadSavedAsync(context)).Settings.Server() is null ? "url" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(ShipFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<ShipReading>>();
        builder.Services.AddSingleton<ShipDailyCounts>();
    }
}
