using HomePort.Integrations;
using HomePort.Integrations.UptimeKuma;

namespace HomePort.Web.Homepage.Widgets.UptimeKuma;

/// <summary>The Uptime Kuma card (docs/spec/homepage.md, item 35): monitor status and response time from <c>/metrics</c>.</summary>
public sealed partial class UptimeKumaWidget
{
    public const string TypeId = "uptimekuma";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await UptimeKumaFeed.LoadSavedAsync(context.Services, context.Aborted);
        return UptimeKumaCard.Build(reading, settings);
    }

    /// <summary>Only the URL is required: an Uptime Kuma without API keys or authentication serves its metrics openly.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        (await context.GetSettingsAsync<UptimeKumaSettings>()).Server() is null ? "uptimeKumaURL" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(UptimeKumaFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<UptimeKumaReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => UptimeKumaCompat.Map(api);
}
