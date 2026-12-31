using HomePort.Integrations;
using HomePort.Integrations.Monitorr;

namespace HomePort.Web.Homepage.Widgets.Monitorr;

/// <summary>The Monitorr card (docs/spec/homepage.md, item 34): which services are online, offline or unresponsive.</summary>
public sealed partial class MonitorrWidget
{
    public const string TypeId = "monitorr";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await MonitorrFeed.LoadSavedAsync(context);
        return MonitorrCard.Build(reading, settings, await Dock.DockApps.LoadAsync(context.Services.GetRequiredService<HomePort.Data.SettingsStore>(), context.Aborted));
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        (await MonitorrFeed.ReadSavedAsync(context)).Server() is null ? "monitorrURL" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(MonitorrFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<MonitorrReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => MonitorrCompat.Map(api);
}
