using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Transmission;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Transmission;

public partial class TransmissionWidget
{
    public const string TypeId = "transmission";

    internal static readonly DownloaderApp App = new(
        TypeId, "Transmission", TransmissionSettings.Section, TransmissionSettings.PasswordSecret, "Password", "username and password", "transmissionURL", null,
        "http://transmission.lan:9091", "torrent", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<TransmissionSettings>(TransmissionSettings.Section, cancellationToken),
        (services, sessions, settings, password, cancellationToken) =>
        {
            var username = ((TransmissionSettings)settings).Username;
            return DownloaderSource.Client<TransmissionClient>(services, TypeId, settings)
                .LoadAsync(sessions, DownloaderSessions.Key(settings, username, password), username, password, cancellationToken);
        });

    internal override DownloaderApp Downloader => App;
}
