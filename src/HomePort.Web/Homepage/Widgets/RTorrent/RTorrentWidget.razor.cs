using HomePort.Integrations.Downloaders;
using HomePort.Integrations.RTorrent;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.RTorrent;

public partial class RTorrentWidget
{
    public const string TypeId = "rtorrent";

    internal static readonly DownloaderApp App = new(
        TypeId, "rTorrent", RTorrentSettings.Section, RTorrentSettings.PasswordSecret, "Password", "username and password", "rTorrentURL", null,
        "http://rtorrent.lan:8080", "torrent", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<RTorrentSettings>(RTorrentSettings.Section, cancellationToken),
        async (services, sessions, settings, password, cancellationToken) =>
        {
            var rtorrent = (RTorrentSettings)settings;
            var exact = rtorrent.HasOverride();
            var key = DownloaderSessions.Key(settings, rtorrent.Username, password, exact ? "override" : "rpc2");
            var queue = await DownloaderSource.Client<RTorrentClient>(services, TypeId, settings)
                .LoadAsync(sessions, key, rtorrent.Username, password, exact, cancellationToken);
            return RTorrentClient.Arrange(queue, rtorrent);
        });

    internal override DownloaderApp Downloader => App;
}
