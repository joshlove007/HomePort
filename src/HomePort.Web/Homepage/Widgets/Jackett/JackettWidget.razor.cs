using HomePort.Integrations;
using HomePort.Web.Homepage.Widgets.Indexers;

namespace HomePort.Web.Homepage.Widgets.Jackett;

/// <summary>
/// The Jackett card (docs/spec/homepage.md, item 29): the indexers Jackett searches, a search over all of them and, for
/// Admins and Co-Admins with <c>homepageJackettBackholeDownload</c> on, sending a result to Jackett's blackhole folder.
/// </summary>
public sealed partial class JackettWidget
{
    public const string TypeId = "jackett";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context) => JackettFeed.Card((await JackettFeed.LoadSavedAsync(context)).Reading);

    /// <summary>Organizr's not_empty check: <c>jackettURL</c> and <c>jackettToken</c>.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, apiKey) = await IndexerSource.ReadSavedAsync(context, IndexerApp.Jackett);
        return IndexerSource.MissingSetting(IndexerApp.Jackett, settings, apiKey);
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(IndexerApp.Jackett.ClientName);
        builder.Services.AddSingleton<UpstreamCache<JackettReading>>();
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => IndexerEndpoints.Map(app, IndexerApp.Jackett);

    public override void MapCompat(RouteGroupBuilder api) => IndexerCompat.Map(api, IndexerApp.Jackett);
}
