using HomePort.Integrations.Downloaders;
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
        (services, sessions, settings, apiKeys, cancellationToken) =>
        {
            // The key that goes with the URL the client uses (both the first of their lists), and a refusal of it pauses.
            var apiKey = SabnzbdSettings.FirstEntry(apiKeys);
            var client = DownloaderSource.Client<SabnzbdClient>(services, TypeId, settings);
            return sessions.CheckedAsync(TypeId, DownloaderSessions.Key(settings, apiKey), () => client.LoadAsync(apiKey, cancellationToken), cancellationToken);
        });

    internal override DownloaderApp Downloader => App;

    public override void MapCompat(RouteGroupBuilder api)
    {
        base.MapCompat(api);
        SabnzbdActions.MapCompat(api);
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => SabnzbdActions.Map(app);
}
