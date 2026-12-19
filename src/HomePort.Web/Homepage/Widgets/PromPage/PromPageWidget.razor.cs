using HomePort.Integrations;
using HomePort.Integrations.PromPage;

namespace HomePort.Web.Homepage.Widgets.PromPage;

/// <summary>The PromPage card (docs/spec/homepage.md, item 36): the status page's services, up or down, with their uptime.</summary>
public sealed partial class PromPageWidget
{
    public const string TypeId = "prompage";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await PromPageFeed.LoadSavedAsync(context);
        return PromPageCard.Build(reading, settings);
    }

    /// <summary>Only the URL is required: PromPage has no authentication of its own.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        (await PromPageFeed.ReadSavedAsync(context)).Settings.Server() is null ? "promPageURL" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(PromPageFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<PromPageReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => PromPageCompat.Map(api);
}
