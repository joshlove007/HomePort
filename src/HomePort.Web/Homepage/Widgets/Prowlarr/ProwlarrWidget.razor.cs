using HomePort.Integrations;
using HomePort.Web.Homepage.Widgets.Indexers;

namespace HomePort.Web.Homepage.Widgets.Prowlarr;

/// <summary>
/// The Prowlarr card (docs/spec/homepage.md, item 30): the indexers with their health and numbers, a search over them
/// and, for Admins and Co-Admins with <c>homepageProwlarrBackholeDownload</c> on, sending a result to Prowlarr's
/// download client.
/// </summary>
public sealed partial class ProwlarrWidget
{
    public const string TypeId = "prowlarr";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (_, reading) = await ProwlarrFeed.LoadSavedAsync(context);
        return ProwlarrFeed.Card(reading, context.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
    }

    /// <summary>Organizr's not_empty check: <c>prowlarrURL</c> and <c>prowlarrToken</c>.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(context, IndexerApp.Prowlarr);
        return IndexerSource.MissingSetting(IndexerApp.Prowlarr, settings, apiKey);
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(IndexerApp.Prowlarr.ClientName);
        builder.Services.AddSingleton<UpstreamCache<ProwlarrReading>>();
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => IndexerEndpoints.Map(app, IndexerApp.Prowlarr);

    public override void MapCompat(RouteGroupBuilder api) => IndexerCompat.Map(api, IndexerApp.Prowlarr);
}
