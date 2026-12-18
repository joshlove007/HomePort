using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.HealthChecks;

/// <summary>
/// The Healthchecks card (docs/spec/homepage.md, item 38): check states from the healthchecks.io Management API. This
/// is only the homepage item; the HealthChecks plugin (docs/spec/plugins.md) is a separate feature.
/// </summary>
public sealed partial class HealthChecksWidget
{
    public const string TypeId = "healthchecks";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await HealthChecksFeed.LoadSavedAsync(context.Services, context.Aborted);
        return HealthChecksCard.Build(reading, settings);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, apiKeys) = await HealthChecksFeed.ReadSavedAsync(context.Services, context.Aborted);
        return HealthChecksFeed.MissingSetting(settings, apiKeys);
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(HealthChecksFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<HealthChecksReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => HealthChecksCompat.Map(api);
}
