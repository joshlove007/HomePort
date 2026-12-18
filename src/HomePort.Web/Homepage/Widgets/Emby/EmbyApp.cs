using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Emby;
using HomePort.Integrations.MediaServer;
using HomePort.Web.Homepage.Widgets.MediaServer;

namespace HomePort.Web.Homepage.Widgets.Emby;

/// <summary>Emby's side of the shared media server widget: its own section <c>homepage.emby</c> and key <c>homepage.emby.apiKey</c>.</summary>
internal sealed class EmbyApp : MediaServerApp
{
    public override string Type => EmbyWidget.Type;

    public override string Title => "Emby";

    public override MediaServerKind Kind => MediaServerKind.Emby;

    public override string SettingsPage => EmbyWidget.SettingsPagePath;

    public override string StreamsKey => "homepageEmbyStreams";

    public override string RecentKey => "homepageEmbyRecent";

    public override string UrlKey => "embyURL";

    public override string ApiKeyKey => "embyToken";

    public override string TabUrlKey => "embyTabURL";

    public override string LinkKey => "homepageEmbyLink";

    public override string? ApiKeySecret => EmbySettings.ApiKeySecret;

    public override async Task<MediaServerWidgetSettings> ReadSettingsAsync(SettingsStore store, CancellationToken cancellationToken) =>
        await store.GetAsync<EmbySettings>(EmbySettings.Section, cancellationToken);

    public override Task SaveSettingsAsync(SettingsStore store, MediaServerWidgetSettings settings, CancellationToken cancellationToken) =>
        store.SaveAsync(EmbySettings.Section, (EmbySettings)settings, cancellationToken);

    public override async Task<MediaConnection> ReadConnectionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<EmbySettings>(EmbySettings.Section, cancellationToken);
        var apiKey = await services.GetRequiredService<SecretStore>().GetAsync(EmbySettings.ApiKeySecret, cancellationToken);
        return Connection(settings, apiKey);
    }

    public override MediaConnection? ConnectionOf(MediaServerWidgetSettings settings) => Connection((EmbySettings)settings, null);

    /// <summary>The connection <paramref name="settings"/> describe (saved or typed on the settings page).</summary>
    public static MediaConnection Connection(EmbySettings settings, string? apiKey) =>
        new(IntegrationServer.TryNormalize(settings.Url, out var url) ? url : null, settings.DisableCertCheck, settings.UseCustomCertificate, apiKey, null);
}
