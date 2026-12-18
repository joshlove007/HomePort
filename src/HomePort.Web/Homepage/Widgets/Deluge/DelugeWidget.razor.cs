using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Deluge;

public partial class DelugeWidget
{
    public const string TypeId = "deluge";

    internal static readonly DownloaderApp App = new(
        TypeId, "Deluge", DelugeSettings.Section, DelugeSettings.PasswordSecret, "Password", "password", "delugeURL", null,
        "http://deluge.lan:8112", "torrent", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<DelugeSettings>(DelugeSettings.Section, cancellationToken),
        (services, sessions, settings, password, cancellationToken) =>
            DownloaderSource.Client<DelugeClient>(services, TypeId, settings)
                .LoadAsync(sessions, DownloaderSessions.Key(settings, password), password, cancellationToken));

    internal override DownloaderApp Downloader => App;
}
