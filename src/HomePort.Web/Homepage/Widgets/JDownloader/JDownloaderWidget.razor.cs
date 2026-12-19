using HomePort.Integrations.Downloaders;
using HomePort.Integrations.JDownloader;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.JDownloader;

public partial class JDownloaderWidget
{
    public const string TypeId = "jdownloader";

    internal static readonly DownloaderApp App = new(
        TypeId, "JDownloader", JDownloaderSettings.Section, JDownloaderSettings.PasswordSecret, "Password", "username and password", "jdownloaderURL", null,
        "http://myjd-api.lan:8080", "package", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<JDownloaderSettings>(JDownloaderSettings.Section, cancellationToken),
        (services, sessions, settings, password, cancellationToken) =>
        {
            var username = ((JDownloaderSettings)settings).Username;
            return DownloaderSource.Client<JDownloaderClient>(services, TypeId, settings)
                .LoadAsync(sessions, DownloaderSessions.Key(settings, username, password), username, password, cancellationToken);
        },
        Note: "HomePort reads JDownloader through a MyJD-API bridge (the rix1337/docker-myjd-api service), which signs in to " +
            "My.JDownloader for it. Enter the bridge's address as the URL. The username and password are the bridge's own optional " +
            "login, not your My.JDownloader account; leave them empty when the bridge has none.");

    internal override DownloaderApp Downloader => App;
}
