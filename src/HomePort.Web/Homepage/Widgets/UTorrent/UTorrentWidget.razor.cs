using HomePort.Integrations.Downloaders;
using HomePort.Integrations.UTorrent;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.UTorrent;

public partial class UTorrentWidget
{
    public const string TypeId = "utorrent";

    internal static readonly DownloaderApp App = new(
        TypeId, "uTorrent", UTorrentSettings.Section, UTorrentSettings.PasswordSecret, "Password", "username and password", "uTorrentURL", null,
        "http://utorrent.lan:8080/gui", "torrent", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<UTorrentSettings>(UTorrentSettings.Section, cancellationToken),
        (services, sessions, settings, password, cancellationToken) =>
        {
            var username = ((UTorrentSettings)settings).Username;
            return DownloaderSource.Client<UTorrentClient>(services, TypeId, settings)
                .LoadAsync(sessions, DownloaderSessions.Key(settings, username, password), username, password, cancellationToken);
        });

    internal override DownloaderApp Downloader => App;
}
