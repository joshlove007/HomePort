using System.Text.Json.Nodes;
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
            var jdownloader = (JDownloaderSettings)settings;
            var endpoint = jdownloader.Endpoint() ?? throw new HttpRequestException("The bridge address isn't a usable http(s) URL.");
            var key = DownloaderSessions.Key(settings, jdownloader.Username, password, endpoint.AbsoluteUri);
            return DownloaderSource.Client<JDownloaderClient>(services, TypeId, settings)
                .LoadAsync(sessions, key, jdownloader.Username, password, endpoint, cancellationToken);
        },
        Note: "HomePort reads JDownloader through a MyJD-API bridge (the rix1337/docker-myjd-api service), which signs in to " +
            "My.JDownloader for it. Enter the bridge's address as the URL. The username and password are the bridge's own optional " +
            "login, not your My.JDownloader account; leave them empty when the bridge has none.",
        CompatContent: CompatContent);

    internal override DownloaderApp Downloader => App;

    /// <summary>
    /// The Organizr queue route's content: downloads in <c>queueItems</c>, and the LinkGrabber's packages by state in
    /// <c>grabberItems</c> (decrypted, ready to add), <c>encryptedItems</c> (links that couldn't be decrypted) and
    /// <c>offlineItems</c>. Each package as the card reads it, without the <c>list</c> it came from. <c>$status</c> is
    /// the bridge's downloader state, whether LinkGrabber is collecting and whether an update is ready, in that order.
    /// </summary>
    private static Dictionary<string, object?> CompatContent(DownloaderSnapshot queue, IReadOnlyList<DownloadItem> items)
    {
        List<JsonObject> From(string list) =>
        [
            .. items.Where(item => DownloaderHttp.Text(item.Upstream, "list") == list).Select(item =>
            {
                var package = (JsonObject)item.Upstream.DeepClone();
                package.Remove("list");
                return package;
            }),
        ];

        return new Dictionary<string, object?>
        {
            ["queueItems"] = From("downloader"),
            ["historyItems"] = false,
            ["grabberItems"] = From("linkgrabber_decrypted"),
            ["encryptedItems"] = From("linkgrabber_failed"),
            ["offlineItems"] = From("linkgrabber_offline"),
            ["$status"] = queue.Status?.DeepClone(),
        };
    }
}
