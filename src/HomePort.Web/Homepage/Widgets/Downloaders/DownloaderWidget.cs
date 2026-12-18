using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Downloaders;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>
/// What the download client widgets (SABnzbd, NZBGet, Transmission, Deluge) have in common: the card's data, the
/// "not set up" check, the HTTP client and the Organizr queue and test routes. Each widget names its
/// <see cref="DownloaderApp"/> and renders a <c>DownloaderCard</c>.
/// </summary>
public abstract class DownloaderWidget : HomepageWidgetComponent
{
    internal abstract DownloaderApp Downloader { get; }

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (settings, queue, failure) = await DownloaderSource.LoadGatedAsync(context, Downloader);
        if (failure is not null)
        {
            throw HomepageGateSnapshot.Changed();
        }

        return DownloaderView.Build(Downloader, queue!, settings, canControl: GroupLevels.Allows(context.CallerGroupId, GroupLevels.CoAdmin));
    }

    public override Task<string?> MissingSettingAsync(HomepageWidgetContext context) => DownloaderSource.MissingSettingAsync(Downloader, context);

    public override void AddServices(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddIntegrationClient(Downloader.Type);
        builder.Services.TryAddSingleton<DownloaderSessions>();
    }

    public override void MapCompat(RouteGroupBuilder api) => DownloaderCompat.Map(api, Downloader);
}
