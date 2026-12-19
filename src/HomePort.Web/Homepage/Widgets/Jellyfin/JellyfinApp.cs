using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.MediaServer;
using HomePort.Web.Homepage.Widgets.MediaServer;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;

namespace HomePort.Web.Homepage.Widgets.Jellyfin;

/// <summary>
/// Jellyfin's side of the shared media server widget. Organizr keeps one <c>jellyfinURL</c>, one <c>jellyfinToken</c>
/// and one pair of certificate options for single sign-on and the homepage (docs/spec/settings.md), so the widget
/// reaches Jellyfin exactly as single sign-on does: the <c>sso.jellyfin</c> address, certificate options and API key
/// (stored or from its file), with single sign-on's stricter certificate rule. Its own section only holds the blocks.
/// </summary>
internal sealed class JellyfinApp : MediaServerApp
{
    public const string ConnectionPage = "/admin/sso/apps#jellyfin";

    public override string Type => JellyfinWidget.Type;

    public override string Title => "Jellyfin";

    public override MediaServerKind Kind => MediaServerKind.Jellyfin;

    public override string SettingsPage => JellyfinWidget.SettingsPagePath;

    public override string StreamsKey => "homepageJellyfinStreams";

    public override string RecentKey => "homepageJellyfinRecent";

    public override string UrlKey => "jellyfinURL";

    public override string ApiKeyKey => "jellyfinToken";

    public override string TabUrlKey => "jellyfinTabURL";

    public override string LinkKey => "homepageJellyfinLink";

    public override async Task<MediaServerWidgetSettings> ReadSettingsAsync(SettingsStore store, CancellationToken cancellationToken) =>
        await store.GetAsync<JellyfinHomepageSettings>(JellyfinHomepageSettings.Section, cancellationToken);

    public override Task SaveSettingsAsync(SettingsStore store, MediaServerWidgetSettings settings, CancellationToken cancellationToken) =>
        store.SaveAsync(JellyfinHomepageSettings.Section, (JellyfinHomepageSettings)settings, cancellationToken);

    public override async Task<MediaConnection> ReadConnectionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var sso = await services.GetRequiredService<SettingsStore>().GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        var apiKey = await JellyfinSso.ApiKeyAsync(services, sso, cancellationToken);
        return new MediaConnection(WithSlash(sso.ApiUrl), sso.DisableCertCheck, sso.UseCustomCertificate, apiKey, WithSlash(SsoUrls.Parse(sso.BrowserUrl)));
    }

    /// <summary>The certificate is checked as for single sign-on, which sends the same key (an https IP address isn't exempt).</summary>
    public override IntegrationTls TlsFor(IntegrationServer server, bool customCaAvailable) => SsoHttp.TlsFor(server, customCaAvailable);

    /// <summary>The address single sign-on sends to: the URL as entered plus one trailing slash.</summary>
    private static Uri? WithSlash(Uri? url) => url is null ? null : url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
}
