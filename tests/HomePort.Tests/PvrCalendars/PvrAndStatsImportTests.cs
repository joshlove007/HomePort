using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Integrations.EmbyLiveTv;
using HomePort.Integrations.JellyStat;
using HomePort.Integrations.Trakt;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PvrCalendars;

public sealed class PvrAndStatsImportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Importing_maps_the_settings_secrets_and_cards_of_couchpotato_sickrage_trakt_emby_live_tv_and_jellystat()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var config = await File.ReadAllTextAsync(organizr.ConfigPath, Cancel);
        var end = config.LastIndexOf("];", StringComparison.Ordinal);
        await File.WriteAllTextAsync(organizr.ConfigPath, config[..end] + """
            	'homepageCouchpotatoEnabled' => true,
            	'homepageCouchpotatoAuth' => '3',
            	'couchpotatoURL' => 'http://cp-one.example.test,http://cp-two.example.test',
            	'couchpotatoToken' => 'fake-cp-one,fake-cp-two',
            	'sickrageURL' => 'https://sickchill.example.test',
            	'sickrageToken' => 'fake-sickrage-key',
            	'sickrageDisableCertCheck' => 'true',
            	'homepageTraktEnabled' => 'true',
            	'traktClientId' => 'fake-trakt-client',
            	'traktClientSecret' => 'fake-trakt-secret',
            	'traktAccessToken' => 'fake-trakt-access',
            	'traktRefreshToken' => 'fake-trakt-refresh',
            	'traktAccessTokenExpires' => '1900000000',
            	'calendarStartTrakt' => '3',
            	'calendarEndTrakt' => '21',
            	'homepageEmbyLiveTVTrackerEnabled' => true,
            	'homepageOrderEmbyLiveTVTracker' => '5',
            	'homepageEmbyLiveTVTrackerDaysShown' => '3',
            	'homepageEmbyLiveTVTrackerCompactView' => 'true',
            	'homepageEmbyLiveTVTrackerRefresh' => '5',
            	'homepageJellyStatEnabled' => true,
            	'homepageJellyStatAuth' => '4',
            	'jellyStatURL' => 'https://stats.example.test',
            	'jellyStatInternalURL' => 'http://jellystat:3000',
            	'jellyStatApikey' => 'fake-jellystat-key',
            	'homepageJellyStatDisplayMode' => 'iframe',
            	'homepageJellyStatIframeHeight' => '600',
            	'homepageJellyStatShowUsers' => false,
            ];
            """, Cancel);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ActivatorUtilities.CreateInstance<OrganizrImport>(services)
            .ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, new ImportOptions(), Cancel);

        var db = services.GetRequiredService<HomePortDb>();
        string[] types = ["couchpotato", "sickrage", "trakt", "embylivetvtracker", "jellystat"];
        var items = await db.HomepageItems.Where(i => types.Contains(i.Type)).OrderBy(i => i.Type).ToListAsync(Cancel);
        Assert.Equal([("couchpotato", true, 3, 14), ("embylivetvtracker", true, 1, 5), ("jellystat", true, 4, 48), ("trakt", true, 1, 14)],
            items.Select(i => (i.Type, i.Enabled, i.RequiredGroupId, i.Order)));

        var store = services.GetRequiredService<SettingsStore>();
        Assert.Equal("http://cp-one.example.test,http://cp-two.example.test", (await store.GetAsync<ServerListSettings>("homepage.couchpotato", Cancel)).Url);
        var sickrage = await store.GetAsync<ServerListSettings>("homepage.sickrage", Cancel);
        Assert.Equal(("https://sickchill.example.test", true), (sickrage.Url, sickrage.DisableCertCheck));
        var trakt = await store.GetAsync<TraktSettings>(TraktSettings.Section, Cancel);
        Assert.Equal(("fake-trakt-client", 3, 21, "1900000000"), (trakt.ClientId, trakt.PastDays, trakt.FutureDays, trakt.AccessTokenExpires));
        var liveTv = await store.GetAsync<EmbyLiveTvSettings>(EmbyLiveTvSettings.Section, Cancel);
        Assert.Equal((3, true, true, 60_000), (liveTv.DaysShown, liveTv.CompactView, liveTv.ShowDuration, liveTv.RefreshMs));
        var jellyStat = await store.GetAsync<JellyStatSettings>(JellyStatSettings.Section, Cancel);
        Assert.Equal(("https://stats.example.test", "http://jellystat:3000", "iframe", 600, false, true),
            (jellyStat.Url, jellyStat.InternalUrl, jellyStat.DisplayMode, jellyStat.IframeHeight, jellyStat.ShowUsers, jellyStat.ShowLibraries));

        var secrets = services.GetRequiredService<SecretStore>();
        Assert.Equal("fake-cp-one,fake-cp-two", await secrets.GetAsync("homepage.couchpotato.token", Cancel));
        Assert.Equal("fake-sickrage-key", await secrets.GetAsync("homepage.sickrage.token", Cancel));
        Assert.Equal("fake-trakt-secret", await secrets.GetAsync(TraktSettings.ClientSecretSecret, Cancel));
        Assert.Equal("fake-trakt-access", await secrets.GetAsync(TraktSettings.AccessTokenSecret, Cancel));
        Assert.Equal("fake-trakt-refresh", await secrets.GetAsync(TraktSettings.RefreshTokenSecret, Cancel));
        Assert.Equal("fake-jellystat-key", await secrets.GetAsync(JellyStatSettings.ApiKeySecret, Cancel));
        Assert.Null(await secrets.GetAsync("unmapped.traktAccessToken", Cancel));

        // Organizr's refresh value for the Emby Live TV item has no known unit, so it stays as imported.
        var unmapped = (await db.Settings.SingleAsync(s => s.Name == SettingsMap.UnmappedSection, Cancel)).Json;
        Assert.Contains("homepageEmbyLiveTVTrackerRefresh", unmapped, StringComparison.Ordinal);
        Assert.DoesNotContain("jellyStat", unmapped, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-", unmapped, StringComparison.Ordinal);
    }
}
