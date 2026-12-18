using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Nzbget;
using HomePort.Web.Homepage.Widgets.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Nzbget;

public partial class NzbgetWidget
{
    public const string TypeId = "nzbget";

    internal static readonly DownloaderApp App = new(
        TypeId, "NZBGet", NzbgetSettings.Section, NzbgetSettings.PasswordSecret, "Password", "username and password", "nzbgetURL", null,
        "http://nzbget.lan:6789", "job", CanPause: false,
        async (store, cancellationToken) => await store.GetAsync<NzbgetSettings>(NzbgetSettings.Section, cancellationToken),
        (services, sessions, settings, password, cancellationToken) =>
        {
            var username = ((NzbgetSettings)settings).Username;
            var client = DownloaderSource.Client<NzbgetClient>(services, TypeId, settings);
            return sessions.CheckedAsync(TypeId, DownloaderSessions.Key(settings, username, password), () => client.LoadAsync(username, password, cancellationToken), cancellationToken);
        });

    internal override DownloaderApp Downloader => App;
}
