using HomePort.Data;
using HomePort.Integrations.AdGuard;
using HomePort.Integrations.Emby;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.Ombi;
using HomePort.Integrations.Pihole;
using HomePort.Integrations.QBittorrent;
using HomePort.Integrations.Tautulli;
using HomePort.Integrations.UniFi;
using HomePort.Integrations.UptimeKuma;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.AdGuard;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Deluge;
using HomePort.Web.Homepage.Widgets.Downloaders;
using HomePort.Web.Homepage.Widgets.Emby;
using HomePort.Web.Homepage.Widgets.HealthChecks;
using HomePort.Web.Homepage.Widgets.JDownloader;
using HomePort.Web.Homepage.Widgets.MediaServer;
using HomePort.Web.Homepage.Widgets.Nzbget;
using HomePort.Web.Homepage.Widgets.Ombi;
using HomePort.Web.Homepage.Widgets.Pihole;
using HomePort.Web.Homepage.Widgets.QBittorrent;
using HomePort.Web.Homepage.Widgets.RTorrent;
using HomePort.Web.Homepage.Widgets.Sabnzbd;
using HomePort.Web.Homepage.Widgets.Tautulli;
using HomePort.Web.Homepage.Widgets.Transmission;
using HomePort.Web.Homepage.Widgets.Unifi;
using HomePort.Web.Homepage.Widgets.UptimeKuma;
using HomePort.Web.Homepage.Widgets.UTorrent;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Every widget settings page that stores a credential: a mask with whitespace around it is still the mask, so it
/// keeps the stored credential and, with a changed URL, is refused like the plain mask instead of being saved as a new value.
/// </summary>
public sealed class SecretMaskTests(HomePortFactory factory) : IClassFixture<HomePortFactory>, IAsyncLifetime
{
    private const string OldUrl = "http://old.example.test";
    private const string NewUrl = "http://new.example.test";
    private const string Original = "synthetic-original";

    private static readonly string[] PaddedMasks = [" ***Secure*** ", "\t***Secure***", "***Secure***\n"];

    private readonly HomePortFactory _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // One host for the class: every case starts from its settings and secrets as they were at start.
    public async ValueTask InitializeAsync() => await _factory.RestoreSettingsAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private delegate Task<AdminError?> Save(IServiceProvider services, CurrentUser admin, string? secret);

    // The widget's settings section, its secret, and its page's save with NewUrl and the given secret.
    private static (string Section, string Secret, Save Save) Widget(string type) => type switch
    {
        "qbittorrent" => (QBittorrentSettings.Section, QBittorrentSettings.PasswordSecret,
            (s, admin, secret) => QBittorrentAdmin.SaveAsync(s, admin, new QBittorrentSettings { Url = NewUrl }, secret, Cancel)),
        "unifi" => (UnifiSettings.Section, UnifiSettings.PasswordSecret,
            (s, admin, secret) => UnifiRules.SaveAsync(s, admin, new UnifiForm(NewUrl, "viewer", secret, null, false, false), Cancel)),
        "uptimekuma" => (UptimeKumaSettings.Section, UptimeKumaSettings.ApiKeySecret,
            (s, admin, secret) => UptimeKumaAdmin.SaveAsync(s.GetRequiredService<HomePortDb>(), s.GetRequiredService<SettingsStore>(), s.GetRequiredService<SecretStore>(),
                TimeProvider.System, admin, new UptimeKumaSettings { Url = NewUrl }, secret, Cancel)),
        "healthchecks" => (HealthChecksSettings.Section, HealthChecksSettings.ApiKeySecret,
            (s, admin, secret) => HealthChecksAdmin.SaveAsync(s.GetRequiredService<HomePortDb>(), s.GetRequiredService<SettingsStore>(), s.GetRequiredService<SecretStore>(),
                TimeProvider.System, admin, new HealthChecksSettings { Url = NewUrl }, secret, Cancel)),
        "tautulli" => (TautulliSettings.Section, TautulliSettings.ApiKeySecret,
            (s, admin, secret) => TautulliAdmin.SaveAsync(s, admin, new TautulliSettings { Url = NewUrl }, secret, Cancel)),
        "sonarr" => Arr(ArrApp.Sonarr),
        "radarr" => Arr(ArrApp.Radarr),
        "lidarr" => Arr(ArrApp.Lidarr),
        "ombi" => (OmbiSettings.Section, OmbiSettings.ApiKeySecret,
            (s, admin, secret) => OmbiAdmin.SaveAsync(s, admin, new OmbiSettings { Url = NewUrl }, secret, Cancel)),
        "adguard" => (AdGuardSettings.Section, AdGuardSettings.PasswordSecret,
            (s, admin, secret) => AdGuardAdmin.SaveAsync(s, admin, new AdGuardForm(new AdGuardSettings { Url = NewUrl }, secret), Cancel)),
        "pihole" => (PiholeSettings.Section, PiholeSettings.TokenSecret,
            (s, admin, secret) => PiholeAdmin.SaveAsync(s, admin, new PiholeForm(new PiholeSettings { Url = NewUrl }, secret), Cancel)),
        "sabnzbd" => Downloader(SabnzbdWidget.App),
        "nzbget" => Downloader(NzbgetWidget.App),
        "transmission" => Downloader(TransmissionWidget.App),
        "deluge" => Downloader(DelugeWidget.App),
        "rtorrent" => Downloader(RTorrentWidget.App),
        "utorrent" => Downloader(UTorrentWidget.App),
        "jdownloader" => Downloader(JDownloaderWidget.App),
        "emby" => (EmbySettings.Section, EmbySettings.ApiKeySecret,
            (s, admin, secret) => MediaServerAdmin.SaveAsync(s, admin, EmbyWidget.App, new EmbySettings { Url = NewUrl }, secret, Cancel)),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static (string, string, Save) Arr(ArrApp app) => (app.Section, app.TokenSecret,
        (s, admin, secret) => ArrAdmin.SaveAsync(s, admin, app, new ArrForm(NewUrl, secret, false, false, false, true, true, true, 7, 30), Cancel));

    private static (string, string, Save) Downloader(DownloaderApp app) => (app.Section, app.SecretName, async (s, admin, secret) =>
    {
        var form = await app.ReadSettings(s.GetRequiredService<SettingsStore>(), Cancel);
        form.Url = NewUrl;
        return await DownloaderAdmin.SaveAsync(s, app, admin, form, secret, Cancel);
    });

    public static TheoryData<string> Widgets =>
    [
        "qbittorrent", "unifi", "uptimekuma", "healthchecks", "tautulli", "sonarr", "radarr", "lidarr", "ombi", "adguard", "pihole",
        "sabnzbd", "nzbget", "transmission", "deluge", "rtorrent", "utorrent", "jdownloader", "emby",
    ];

    [Theory]
    [MemberData(nameof(Widgets))]
    public async Task A_padded_mask_with_a_changed_url_is_refused_and_keeps_the_stored_credential(string type)
    {
        var (section, secretName, save) = Widget(type);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(section, new { url = OldUrl }, Cancel));
        await InScopeAsync(s => s.GetRequiredService<SecretStore>().SetAsync(secretName, Original, Cancel));
        var admin = await AdminAsync();

        foreach (var mask in PaddedMasks)
        {
            var refused = await InScopeAsync(s => save(s, admin, mask));

            Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused?.Status);
            Assert.Equal(Original, await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(secretName, Cancel)));
            Assert.Contains(OldUrl, await StoredJsonAsync(section), StringComparison.Ordinal);
        }

        // The same form with the credential typed again is fine: the refusals above were the "type it again" rule.
        Assert.Null(await InScopeAsync(s => save(s, admin, "synthetic-retyped")));
        Assert.Equal("synthetic-retyped", await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(secretName, Cancel)));
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private async Task InScopeAsync(Func<IServiceProvider, Task> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider);
    }

    private Task<string> StoredJsonAsync(string section) =>
        _factory.QueryAsync(db => db.Settings.Where(s => s.Name == section).Select(s => s.Json).SingleAsync(Cancel));

    /// <summary>An admin as an open settings page knows them (with their session).</summary>
    private async Task<CurrentUser> AdminAsync()
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("mask-admin"), GroupLevels.Admin);
        (await _factory.SignedInClientAsync(user)).Dispose();
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session.Id);
    }
}
