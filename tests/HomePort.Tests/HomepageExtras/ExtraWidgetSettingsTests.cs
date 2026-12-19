using System.Net;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Monitorr;
using HomePort.Integrations.OpenMeteo;
using HomePort.Integrations.PromPage;
using HomePort.Integrations.Stripe;
using HomePort.Integrations.YouTube;
using HomePort.Web.Homepage.Widgets.CustomHtml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

/// <summary>The custom HTML, Weather &amp; Air, Monitorr, PromPage, Donate and Misc keys through the importer and the config API (docs/import.md).</summary>
public sealed class ExtraWidgetSettingsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_import_fills_the_sections_secrets_and_widgets_with_organizrs_defaults()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            	'homepageCustomHTML01Enabled' => true,
            	'homepageCustomHTML01Auth' => '3',
            	'customHTML01' => '<p>Imported block</p>',
            	'homepageOrdercustomhtml01' => '5',
            	'homepageWeatherAndAirEnabled' => true,
            	'homepageWeatherAndAirLatitude' => '51.5',
            	'homepageWeatherAndAirLongitude' => '-0.12',
            	'homepageWeatherAndAirUnits' => 'metric',
            	'homepageWeatherAndAirWeatherEnabled' => true,
            	'homepageMonitorrEnabled' => true,
            	'monitorrURL' => 'http://monitorr.example.test',
            	'monitorrCompact' => true,
            	'homepagePromPageEnabled' => true,
            	'promPageURL' => 'http://prompage.example.test',
            	'promPageToken' => 'fake-prompage-import-token',
            	'homepageDonateEnabled' => true,
            	'homepageDonateSecretToken' => 'sk_test_fake-import',
            	'homepageDonatePublicToken' => 'pk_test_fake-import',
            	'homepageDonateProductID' => 'prod_FakeImport',
            	'homepageDonateMinimum' => '500',
            	'youtubeAPI' => 'fake-youtube-import-key',
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, null, Cancel);
        }

        await using var read = factory.Services.CreateAsyncScope();
        var store = read.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = read.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal("<p>Imported block</p>", (await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(1), Cancel)).Html);
        var weather = await store.GetAsync<WeatherSettings>(WeatherSettings.Section, Cancel);
        // Organizr's defaults come along: air quality and pollen were left out, so they're off.
        Assert.Equal(("51.5", "-0.12", true, true, false, false), (weather.Latitude, weather.Longitude, weather.Metric, weather.WeatherEnabled, weather.AirQualityEnabled, weather.PollenEnabled));
        var monitorr = await store.GetAsync<MonitorrSettings>(MonitorrSettings.Section, Cancel);
        Assert.Equal(("http://monitorr.example.test", true, "Monitorr"), (monitorr.Url, monitorr.Compact, monitorr.Header));
        Assert.Equal("http://prompage.example.test", (await store.GetAsync<PromPageSettings>(PromPageSettings.Section, Cancel)).Url);
        var donate = await store.GetAsync<DonateSettings>(DonateSettings.Section, Cancel);
        Assert.Equal(("prod_FakeImport", 500, "usd"), (donate.ProductId, donate.Minimum, donate.Currency));
        Assert.Equal("fake-prompage-import-token", await secrets.GetAsync(PromPageSettings.TokenSecret, Cancel));
        Assert.Equal("sk_test_fake-import", await secrets.GetAsync(DonateSettings.SecretKeySecret, Cancel));
        Assert.Equal("pk_test_fake-import", await secrets.GetAsync(DonateSettings.PublicKeySecret, Cancel));
        Assert.Equal("fake-youtube-import-key", await secrets.GetAsync(YouTubeClient.ApiKeySecret, Cancel));

        var items = await read.ServiceProvider.GetRequiredService<HomePortDb>().HomepageItems.AsNoTracking().ToDictionaryAsync(i => i.Type, Cancel);
        Assert.Equal((true, 3, 5), (items["customhtml01"].Enabled, items["customhtml01"].RequiredGroupId, items["customhtml01"].Order));
        Assert.Equal((true, 1, 23), (items["weather"].Enabled, items["weather"].RequiredGroupId, items["weather"].Order));
        Assert.Equal((true, 1, 22), (items["monitorr"].Enabled, items["monitorr"].RequiredGroupId, items["monitorr"].Order));
        // Organizr shows PromPage to everyone and defaults Donate to group 999.
        Assert.Equal((true, GroupLevels.Guest, 45), (items["prompage"].Enabled, items["prompage"].RequiredGroupId, items["prompage"].Order));
        Assert.Equal((true, GroupLevels.Guest, 41), (items["donate"].Enabled, items["donate"].RequiredGroupId, items["donate"].Order));

        var allSettings = string.Join('\n', await read.ServiceProvider.GetRequiredService<HomePortDb>().Settings.Select(s => s.Json).ToListAsync(Cancel));
        Assert.DoesNotContain("fake-prompage-import-token", allSettings, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_test_fake-import", allSettings, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-youtube-import-key", allSettings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_config_api_masks_the_new_secrets_reads_defaults_and_binds_the_prompage_token()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.Admin));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.CoAdmin));

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal(GroupLevels.Guest, config.GetProperty("homepageDonateAuth").GetInt32());
        Assert.Equal(1, config.GetProperty("homepageMonitorrAuth").GetInt32());
        Assert.Equal(3_600_000, config.GetProperty("homepageWeatherAndAirRefresh").GetInt32());
        Assert.Equal("Status Page", config.GetProperty("homepagePromPageHeader").GetString());

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new
        {
            promPageURL = "http://prompage.example.test",
            promPageToken = "fake-config-token",
            homepageDonateSecretToken = "sk_test_fake-config",
            youtubeAPI = "fake-config-youtube",
        })).AssertSuccess("Config items updated");
        config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        foreach (var key in new[] { "promPageToken", "homepageDonateSecretToken", "youtubeAPI" })
        {
            Assert.Equal("***Secure***", config.GetProperty(key).GetString());
        }

        Assert.DoesNotContain("fake-config", config.GetRawText(), StringComparison.Ordinal);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { promPageURL = "http://evil.example.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send promPageToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { homepageDonateProductID = "prod_CoAdmin" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { monitorrDisableCertCheck = true })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }
}
