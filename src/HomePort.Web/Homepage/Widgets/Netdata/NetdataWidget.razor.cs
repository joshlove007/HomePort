using HomePort.Integrations;
using HomePort.Integrations.Netdata;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>The Netdata card (docs/spec/homepage.md, item 33): up to seven gauges or charts from Netdata's data API.</summary>
public sealed partial class NetdataWidget
{
    public const string TypeId = "netdata";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (slots, reading) = await NetdataFeed.LoadSavedAsync(context.Services, context.Aborted);
        return NetdataCard.Build(slots, reading);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        (await context.GetSettingsAsync<NetdataSettings>()).Server() is null ? "netdataURL" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(NetdataFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<NetdataReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => NetdataCompat.Map(api);
}
