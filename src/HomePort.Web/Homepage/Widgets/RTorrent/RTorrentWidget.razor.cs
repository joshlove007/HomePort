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
            var endpoint = rtorrent.Endpoint() ?? throw new HttpRequestException("The XML-RPC address isn't a usable http(s) URL.");
            var key = DownloaderSessions.Key(settings, rtorrent.Username, password, endpoint.AbsoluteUri);
            var queue = await DownloaderSource.Client<RTorrentClient>(services, TypeId, settings)
                .LoadAsync(sessions, key, rtorrent.Username, password, endpoint, cancellationToken);
            return RTorrentClient.Arrange(queue, rtorrent);
        });

    internal override DownloaderApp Downloader => App;
}
