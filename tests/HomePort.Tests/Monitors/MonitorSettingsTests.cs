using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.Netdata;
using HomePort.Integrations.UptimeKuma;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Monitors;

/// <summary>The monitoring widgets' Organizr keys through the importer and the config API (docs/import.md).</summary>
public sealed class MonitorSettingsTests
{
    private static readonly string[] Types = ["uptimekuma", "healthchecks", "netdata"];

    private static readonly string[] AdminOnlyKeys = ["uptimeKumaURL", "netdataURL", "netdataDisableCertCheck", "healthChecksUseCustomCertificate"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_import_fills_the_sections_secrets_and_widgets()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            	'homepageUptimeKumaEnabled' => 'true',
            	'homepageUptimeKumaAuth' => '4',
            	'homepageOrderUptimeKuma' => '7',
            	'uptimeKumaURL' => 'http://kuma.example.test:3001',
            	'uptimeKumaToken' => 'uk1_fake-import-key',
            	'homepageUptimeKumaCompact' => false,
            	'homepageHealthChecksEnabled' => true,
            	'healthChecksToken' => 'fake-hc-key-a,fake-hc-key-b',
            	'healthChecksURL' => 'https://hc.example.test/api/v1/checks/,https://healthchecks.io/api/v1/checks/',
            	'healthChecksTags' => 'prod',
            	'homepageNetdataEnabled' => true,
            	'netdataURL' => 'http://netdata.example.test:19999',
            	'netdata2Enabled' => true,
            	'netdata2Data' => 'ram',
            	'netdata2Chart' => 'easypiechart',
            	'netdata2sm' => false,
            	'netdataCustom' => '{"wan": {"chart": "net.eth0"}}',
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, null, Cancel);
        }

        await using var read = factory.Services.CreateAsyncScope();
        var store = read.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = read.ServiceProvider.GetRequiredService<SecretStore>();
        var kuma = await store.GetAsync<UptimeKumaSettings>(UptimeKumaSettings.Section, Cancel);
        Assert.Equal(("http://kuma.example.test:3001", false, true, 60_000), (kuma.Url, kuma.Compact, kuma.ShowLatency, kuma.RefreshMs));
        Assert.Equal("uk1_fake-import-key", await secrets.GetAsync(UptimeKumaSettings.ApiKeySecret, Cancel));
        var hc = await store.GetAsync<HealthChecksSettings>(HealthChecksSettings.Section, Cancel);
        Assert.Equal(2, hc.Servers()!.Count);
        Assert.Equal("prod", hc.Tags);
        Assert.Equal("fake-hc-key-a,fake-hc-key-b", await secrets.GetAsync(HealthChecksSettings.ApiKeySecret, Cancel));
        var netdata = await store.GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel);
        Assert.Equal("net.eth0", NetdataMetrics.Find("wan", netdata.Custom)?.Chart);
        var slot2 = await store.GetAsync<NetdataChartSettings>(NetdataChartSettings.SectionFor(2), Cancel);
        Assert.Equal((true, "ram", "easypiechart", false, true), (slot2.Enabled, slot2.Data, slot2.Chart, slot2.Sm, slot2.Md));
        Assert.False((await store.GetAsync<NetdataChartSettings>(NetdataChartSettings.SectionFor(1), Cancel)).Enabled);

        var items = await read.ServiceProvider.GetRequiredService<HomePortDb>().HomepageItems.AsNoTracking().ToDictionaryAsync(i => i.Type, Cancel);
        Assert.Equal((true, 4, 7), (items["uptimekuma"].Enabled, items["uptimekuma"].RequiredGroupId, items["uptimekuma"].Order));
        Assert.Equal((true, 1, 17), (items["healthchecks"].Enabled, items["healthchecks"].RequiredGroupId, items["healthchecks"].Order));
        Assert.Equal((true, 25), (items["netdata"].Enabled, items["netdata"].Order));

        // The settings no longer sit in the unmapped bag, and the keys never reach a settings section.
        var unmapped = await store.GetAsync<Dictionary<string, JsonNode?>>(SettingsMap.UnmappedSection, Cancel);
        Assert.DoesNotContain("uptimeKumaURL", unmapped.Keys);
        var allSettings = string.Join('\n', await read.ServiceProvider.GetRequiredService<HomePortDb>().Settings.Select(s => s.Json).ToListAsync(Cancel));
        Assert.DoesNotContain("fake-import-key", allSettings, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-hc-key", allSettings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_homepage_renders_the_three_cards_and_their_settings_pages_are_for_co_admins()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            foreach (var type in Types)
            {
                db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User });
            }

            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            await store.SaveAsync(UptimeKumaSettings.Section, new UptimeKumaSettings { Url = "http://kuma.example.test" }, Cancel);
            await store.SaveAsync(NetdataSettings.Section, new NetdataSettings { Url = "http://netdata.example.test", RefreshMs = 20_000 }, Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(HealthChecksSettings.ApiKeySecret, "fake-hc-page-key", Cancel);
        }

        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("page"), GroupLevels.User));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("page"), GroupLevels.CoAdmin));

        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-widget=\"uptimekuma\"", home, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"healthchecks\"", home, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"netdata\"", home, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"20000\"", home, StringComparison.Ordinal);
        Assert.Contains("data-hp-attr=\"d:arc; stroke:colour\"", home, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-hc-page-key", home, StringComparison.Ordinal);
        foreach (var path in Types.Select(type => "/admin/homepage/" + type))
        {
            using var page = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Cancel);
            using var refused = await user.GetAsync(new Uri(path, UriKind.Relative), Cancel);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.DoesNotContain("fake-hc-page-key", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == path).Group);
        }
    }

    [Fact]
    public async Task The_config_api_masks_the_keys_reads_defaults_and_binds_keys_to_their_urls()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.Admin));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.CoAdmin));

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal("https://healthchecks.io/api/v1/checks/", config.GetProperty("healthChecksURL").GetString());
        Assert.Equal(10_000, config.GetProperty("homepageNetdataRefresh").GetInt32());
        Assert.True(config.GetProperty("netdata3md").GetBoolean());
        Assert.Equal("{}", config.GetProperty("netdataCustom").GetString());
        Assert.Equal(44, config.GetProperty("homepageOrderUptimeKuma").GetInt32());

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { uptimeKumaURL = "http://kuma.example.test", uptimeKumaToken = "uk1_fake-config-key", healthChecksToken = "fake-hc" }))
            .AssertSuccess("Config items updated");
        config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal("***Secure***", config.GetProperty("uptimeKumaToken").GetString());
        Assert.Equal("***Secure***", config.GetProperty("healthChecksToken").GetString());

        // A stored key never follows a new URL on its own, and only admins change connections or certificate checks.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { uptimeKumaURL = "http://evil.example.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send uptimeKumaToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksURL = "https://healthchecks.io/api/v1/checks/,https://evil.example.test/" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send healthChecksToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksDisableCertCheck = true }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send healthChecksToken again: with these changes it would go to another address or with a weaker certificate check.");

        // The list is compared URL by URL: as one URL, ".." would resolve across the comma and hide the new host.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksURL = "http://a.test/p,http://q.test", healthChecksToken = "fake-hc-a,fake-hc-q" }))
            .AssertSuccess("Config items updated");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksURL = "http://a.test/p,http://evil.test/../q.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send healthChecksToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksURL = "http://q.test,http://a.test/p" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send healthChecksToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { healthChecksURL = " http://a.test/p/ , http://q.test/" }))
            .AssertSuccess("Config items updated");
        foreach (var key in AdminOnlyKeys)
        {
            (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new JsonObject { [key] = "x" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdata1Data = "cpu", netdata1Enabled = true, homepageNetdataRefresh = 15000 }))
            .AssertSuccess("Config items updated");
        await using var scope = factory.Services.CreateAsyncScope();
        var slot = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<NetdataChartSettings>(NetdataChartSettings.SectionFor(1), Cancel);
        Assert.Equal((true, "cpu", true), (slot.Enabled, slot.Data, slot.Lg));
    }

    [Fact]
    public async Task Netdata_custom_charts_are_checked_as_charts_not_group_mappings()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.Admin));
        const string Wan = """{"wan":{"chart":"net.eth0","dimensions":"received","max":1000}}""";

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdataCustom = Wan })).AssertSuccess("Config items updated");
        var read = (await CompatCalls.GetAsync(admin, "/api/v2/config/netdataCustom")).Data.GetString();
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdataCustom = read })).AssertSuccess("Config items updated");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdataCustom = """{"x":{"chart":"a b"}}""" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "netdataCustom is invalid");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdataCustom = """{"x":4}""" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "netdataCustom is invalid");
        // Group mappings are still group ids.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { oidcGroupMappings = Wan })).AssertError(HttpStatusCode.UnprocessableEntity, "oidcGroupMappings is invalid");

        // An imported value HomePort doesn't read as charts can still be saved back unchanged.
        await factory.UpdateAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Name == NetdataSettings.Section, Cancel);
            row.Json = """{"custom":{"organizr-style":{"url":"/api/v1/data?chart=x"}}}""";
            await db.SaveChangesAsync(Cancel);
        });
        var imported = (await CompatCalls.GetAsync(admin, "/api/v2/config/netdataCustom")).Data.GetString();
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { netdataCustom = imported, homepageNetdataRefresh = 20000 })).AssertSuccess("Config items updated");
        await using var scope = factory.Services.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel);
        Assert.Equal(20_000, saved.RefreshMs);
        Assert.True(saved.Custom.ContainsKey("organizr-style"));
    }
}
