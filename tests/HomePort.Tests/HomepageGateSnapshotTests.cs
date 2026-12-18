using System.Net;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.QBittorrent;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Tautulli;
using HomePort.Integrations.Transmission;
using HomePort.Web.Homepage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// A card's data is loaded with the settings it was authorized with (<see cref="HomepageWidgetContext.SnapshotAsync"/>): a
/// request that passed the gate before an admin's save never loads with the settings that save wrote.
/// </summary>
public sealed class HomepageGateSnapshotTests : IDisposable
{
    private readonly Recorder _upstream = new();
    private readonly HomePortFactory _factory;

    public HomepageGateSnapshotTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var client in new[] { "sabnzbd", "nzbget", "transmission", "deluge", "sonarr", "tautulli", "qbittorrent" })
                {
                    foreach (var tls in Enum.GetValues<IntegrationTls>())
                    {
                        services.AddHttpClient(IntegrationHttp.ClientName(client, tls)).ConfigurePrimaryHttpMessageHandler(() => _upstream);
                    }
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _upstream.Dispose();
    }

    public static TheoryData<string, bool> Widgets => new()
    {
        { "sabnzbd", false }, { "nzbget", true }, { "transmission", false }, { "deluge", true },
        { "sonarr", false }, { "sonarrqueue", true }, { "tautulli", false }, { "qbittorrent", true },
    };

    [Theory]
    [MemberData(nameof(Widgets))]
    public async Task A_load_racing_a_save_uses_the_settings_the_gate_checked(string type, bool disable)
    {
        var widget = _factory.Services.GetRequiredService<HomepageWidgets>().Find(type)!;
        var (secretName, settings) = Settings(type, "http://old.test");
        var item = new HomepageItem { Type = type, Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User };
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(item);
            await db.SaveChangesAsync(Cancel);
            await new SettingsStore(db, TimeProvider.System).SaveAsync<object>(widget.SettingsSection, settings, Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(secretName, "synthetic-secret", Cancel);
        var (context, failure) = await HomepageGate.CheckAsync(new DefaultHttpContext { RequestServices = scope.ServiceProvider }, widget, GroupLevels.User);
        Assert.Null(failure);

        // An admin's save switches the item off (or raises its group) and points it elsewhere after the gate passed...
        await _factory.UpdateAsync(async db =>
        {
            var stored = await db.HomepageItems.FindAsync([item.Id], Cancel);
            (stored!.Enabled, stored.RequiredGroupId) = disable ? (false, GroupLevels.User) : (true, GroupLevels.Admin);
            await new SettingsStore(db, TimeProvider.System).SaveAsync<object>(widget.SettingsSection, Settings(type, "http://new.test").Settings, Cancel);
            await db.SaveChangesAsync(Cancel);
        });

        // ...and the request still loads with what the gate authorized, never with the new settings.
        try
        {
            await widget.Create().LoadAsync(context!);
        }
        catch (HttpRequestException)
        {
            // The recorder answers 503, which most cards report as an app that couldn't be read.
        }

        Assert.Contains("old.test", _upstream.Hosts);
        Assert.DoesNotContain("new.test", _upstream.Hosts);
    }

    private static (string Secret, object Settings) Settings(string type, string url) => type switch
    {
        "sabnzbd" => (SabnzbdSettings.ApiKeySecret, new SabnzbdSettings { Url = url }),
        "nzbget" => (NzbgetSettings.PasswordSecret, new NzbgetSettings { Url = url, Username = "synthetic" }),
        "transmission" => (TransmissionSettings.PasswordSecret, new TransmissionSettings { Url = url, Username = "synthetic" }),
        "deluge" => (DelugeSettings.PasswordSecret, new DelugeSettings { Url = url }),
        "tautulli" => (TautulliSettings.ApiKeySecret, new TautulliSettings { Url = url }),
        "qbittorrent" => (QBittorrentSettings.PasswordSecret, new QBittorrentSettings { Url = url, Username = "synthetic" }),
        _ => ("homepage.sonarr.token", new ArrSettings { Url = url }),
    };

    /// <summary>Records the host of every request and answers 503.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Hosts { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Enqueue(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
