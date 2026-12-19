using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.Octoprint;

/// <summary>The OctoPrint card (docs/spec/homepage.md, item 37): job progress, temperatures and state from <c>/api/job</c> and <c>/api/printer</c>.</summary>
public sealed partial class OctoprintWidget
{
    public const string TypeId = "octoprint";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, reading) = await OctoprintFeed.LoadSavedAsync(context);
        return OctoprintCard.Build(reading, settings);
    }

    /// <summary>Organizr's not_empty check: <c>octoprintURL</c> and <c>octoprintToken</c>.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, apiKey) = await OctoprintFeed.ReadSavedAsync(context);
        return settings.Server() is null ? "octoprintURL" : string.IsNullOrEmpty(apiKey) ? "octoprintToken" : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(OctoprintFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<OctoprintReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api) => OctoprintCompat.Map(api);
}
