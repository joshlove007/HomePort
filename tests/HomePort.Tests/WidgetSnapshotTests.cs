using HomePort.Data;
using HomePort.Integrations.AdGuard;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.Netdata;
using HomePort.Integrations.Pihole;
using HomePort.Integrations.Plex;
using HomePort.Integrations.QBittorrent;
using HomePort.Integrations.UniFi;
using HomePort.Integrations.UptimeKuma;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.AdGuard;
using HomePort.Web.Homepage.Widgets.HealthChecks;
using HomePort.Web.Homepage.Widgets.Netdata;
using HomePort.Web.Homepage.Widgets.Pihole;
using HomePort.Web.Homepage.Widgets.Plex;
using HomePort.Web.Homepage.Widgets.QBittorrent;
using HomePort.Web.Homepage.Widgets.Unifi;
using HomePort.Web.Homepage.Widgets.UptimeKuma;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// A widget's data routes load from the settings the gate checked: the gate reads them into the request's snapshot, so a
/// save that lands between the gate and the load can't pair the old gate with the new settings (and secrets).
/// </summary>
public sealed class WidgetSnapshotTests : IDisposable
{
    private const string OldUrl = "http://old.example.test";
    private const string NewUrl = "http://new.example.test";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    // The widget's section and secret, and how its routes read the URL from the request's snapshot.
    private static (string Section, string? Secret, Func<HomepageWidgetContext, Task<string>> SnapshotUrl) Widget(string type) => type switch
    {
        "plex" => (PlexSettings.Section, PlexSettings.TokenSecret, async c => (await PlexSource.ReadSavedAsync(c)).Settings.Url),
        "qbittorrent" => (QBittorrentSettings.Section, QBittorrentSettings.PasswordSecret, async c => (await QBittorrentSource.ReadSavedAsync(c)).Settings.Url),
        "unifi" => (UnifiSettings.Section, UnifiSettings.PasswordSecret, async c => (await UnifiConnect.LoadSavedAsync(c)).Settings.Url),
        "pihole" => (PiholeSettings.Section, PiholeSettings.TokenSecret, async c => (await PiholeSource.ReadSavedAsync(c)).Settings.Url),
        "adguard" => (AdGuardSettings.Section, AdGuardSettings.PasswordSecret, async c => (await AdGuardSource.ReadSavedAsync(c)).Settings.Url),
        "uptimekuma" => (UptimeKumaSettings.Section, UptimeKumaSettings.ApiKeySecret, async c => (await UptimeKumaFeed.ReadSavedAsync(c)).Settings.Url),
        "healthchecks" => (HealthChecksSettings.Section, HealthChecksSettings.ApiKeySecret, async c => (await HealthChecksFeed.ReadSavedAsync(c)).Settings.Url),
        "netdata" => (NetdataSettings.Section, null, async c => (await NetdataFeed.ReadSavedAsync(c)).Settings.Url),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static TheoryData<string> Widgets => ["plex", "qbittorrent", "unifi", "pihole", "adguard", "uptimekuma", "healthchecks", "netdata"];

    [Theory]
    [MemberData(nameof(Widgets))]
    public async Task The_data_is_loaded_from_the_settings_the_gate_checked(string type)
    {
        var (section, secret, snapshotUrl) = Widget(type);
        await SaveAsync(section, secret, OldUrl, "synthetic-old");
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var widget = scope.ServiceProvider.GetRequiredService<HomepageWidgets>().Find(type)!;

        var (context, failure) = await HomepageGate.CheckAsync(http, widget, GroupLevels.Admin);
        // An admin moves the app (and its credential) after the gate passed, before the data is loaded.
        await SaveAsync(section, secret, NewUrl, "synthetic-new");

        Assert.Null(failure);
        Assert.Equal(OldUrl, await snapshotUrl(context!));
    }

    /// <summary>Settings (and credentials) the widget counts as set up, at <paramref name="url"/>.</summary>
    private async Task SaveAsync(string section, string? secretName, string url, string secret)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, new { url, username = "viewer" }, Cancel);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        if (secretName is not null)
        {
            await secrets.SetAsync(secretName, secret, Cancel);
        }

        await secrets.SetAsync(PlexSettings.MachineIdSecret, "0123abcd4567ef89", Cancel);
    }
}
