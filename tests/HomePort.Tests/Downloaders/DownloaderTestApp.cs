using System.Net;
using HomePort.Data;
using HomePort.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Downloaders;

/// <summary>HomePort with the download client widgets pointed at fakes.</summary>
internal sealed class DownloaderTestApp : IDisposable
{
    public DownloaderTestApp(TimeSpan? requestTimeout = null, Action<IServiceCollection>? configure = null)
    {
        Factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var (type, fake) in new (string, HttpMessageHandler)[] { ("sabnzbd", Sabnzbd), ("nzbget", Nzbget), ("transmission", Transmission), ("deluge", Deluge), ("rtorrent", RTorrent), ("utorrent", UTorrent), ("jdownloader", JDownloader) })
                {
                    foreach (var tls in Enum.GetValues<IntegrationTls>())
                    {
                        services.AddHttpClient(IntegrationHttp.ClientName(type, tls)).ConfigurePrimaryHttpMessageHandler(() => fake);
                    }
                }

                if (requestTimeout is { } timeout)
                {
                    services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = timeout);
                }

                configure?.Invoke(services);
            },
        };
    }

    public HomePortFactory Factory { get; }

    public FakeSabnzbd Sabnzbd { get; } = new();

    public FakeNzbget Nzbget { get; } = new();

    public FakeTransmission Transmission { get; } = new();

    public FakeDeluge Deluge { get; } = new();

    public FakeRTorrent RTorrent { get; } = new();

    public FakeUTorrent UTorrent { get; } = new();

    public FakeJDownloader JDownloader { get; } = new();

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Adds the widget's item, saves its settings and stores its credential (unless null).</summary>
    public async Task SetUpAsync(string type, object settings, string secretName, string? secret, bool enabled = true, int groupId = GroupLevels.User)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = enabled, Order = 5, RequiredGroupId = groupId });
        await db.SaveChangesAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(settingsSection(type), settings, Cancel);
        if (secret is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(secretName, secret, Cancel);
        }

        static string settingsSection(string type) => $"homepage.{type}";
    }

    public async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(CompatCalls.Unique("dl"), groupId));

    /// <summary>A card's data as homepage.js gets it.</summary>
    public static async Task<(HttpStatusCode Status, string Body)> DataAsync(HttpClient client, string type)
    {
        using var response = await client.GetHomepageDataAsync(new Uri($"/homepage/data/{type}", UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <summary>Nothing the app logged mentions <paramref name="secret"/>.</summary>
    public void AssertNotLogged(string secret) =>
        Assert.DoesNotContain(Factory.Logs.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal));

    public void Dispose()
    {
        Factory.Dispose();
        Sabnzbd.Dispose();
        Nzbget.Dispose();
        Transmission.Dispose();
        Deluge.Dispose();
        RTorrent.Dispose();
        UTorrent.Dispose();
        JDownloader.Dispose();
    }
}
