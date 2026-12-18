using HomePort.Integrations.Sabnzbd;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Sabnzbd;

public partial class SabnzbdWidget
{
    public const string TypeId = "sabnzbd";

    internal static readonly DownloaderApp App = new(
        TypeId, "SABnzbd", SabnzbdSettings.Section, SabnzbdSettings.ApiKeySecret, "API key", "API key", "sabnzbdURL", "sabnzbdToken",
        "http://sabnzbd.lan:8080", "job", CanPause: true,
        async (store, cancellationToken) => await store.GetAsync<SabnzbdSettings>(SabnzbdSettings.Section, cancellationToken),
        (services, _, settings, apiKey, cancellationToken) =>
            DownloaderSource.Client<SabnzbdClient>(services, TypeId, settings).LoadAsync(SabnzbdSettings.FirstEntry(apiKey), cancellationToken));

    internal override DownloaderApp Downloader => App;

    public override void MapCompat(RouteGroupBuilder api)
    {
        base.MapCompat(api);
        SabnzbdActions.MapCompat(api);
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => SabnzbdActions.Map(app);
}
