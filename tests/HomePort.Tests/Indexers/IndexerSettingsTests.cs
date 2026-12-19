using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.OctoPrint;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Indexers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Indexers;

/// <summary>The Jackett, Prowlarr and OctoPrint widgets' Organizr keys, pages and admin rules (docs/import.md).</summary>
public sealed class IndexerSettingsTests
{
    private static readonly string[] Types = ["jackett", "prowlarr", "octoprint"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_import_fills_the_sections_secrets_and_widgets()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            	'homepageJackettEnabled' => true,
            	'homepageJackettAuth' => '2',
            	'jackettURL' => 'http://jackett.example.test:9117',
            	'jackettToken' => 'fakejackettimportkey',
            	'homepageJackettBackholeDownload' => true,
            	'homepageProwlarrEnabled' => true,
            	'homepageOrderProwlarr' => '5',
            	'ProwlarrURL' => '',
            	'prowlarrURL' => 'http://prowlarr.example.test:9696',
            	'prowlarrToken' => 'fakeprowlarrimportkey',
            	'prowlarrDisableCertCheck' => true,
            	'homepageOctoprintEnabled' => true,
            	'octoprintURL' => 'http://octopi.example.test',
            	'octoprintToken' => 'FAKEOCTOPRINTIMPORTKEY',
            	'octoprintHeader' => 'Printer',
            	'homepageOctoprintRefresh' => '20000',
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, null, Cancel);
        }

        await using var read = factory.Services.CreateAsyncScope();
        var store = read.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = read.ServiceProvider.GetRequiredService<SecretStore>();
        var jackett = await store.GetAsync<IndexerSettings>(IndexerApp.Jackett.Section, Cancel);
        Assert.Equal(("http://jackett.example.test:9117", true, false), (jackett.Url, jackett.BlackholeDownload, jackett.DisableCertCheck));
        var prowlarr = await store.GetAsync<IndexerSettings>(IndexerApp.Prowlarr.Section, Cancel);
        Assert.Equal(("http://prowlarr.example.test:9696", false, true), (prowlarr.Url, prowlarr.BlackholeDownload, prowlarr.DisableCertCheck));
        var octoprint = await store.GetAsync<OctoPrintSettings>(OctoPrintSettings.Section, Cancel);
        Assert.Equal(("http://octopi.example.test", "Printer", true, 20_000), (octoprint.Url, octoprint.Header, octoprint.HeaderToggle, octoprint.RefreshMs));
        Assert.Equal("fakejackettimportkey", await secrets.GetAsync(IndexerApp.Jackett.ApiKeySecret, Cancel));
        Assert.Equal("fakeprowlarrimportkey", await secrets.GetAsync(IndexerApp.Prowlarr.ApiKeySecret, Cancel));
        Assert.Equal("FAKEOCTOPRINTIMPORTKEY", await secrets.GetAsync(OctoPrintSettings.ApiKeySecret, Cancel));

        var items = await read.ServiceProvider.GetRequiredService<HomePortDb>().HomepageItems.AsNoTracking().ToDictionaryAsync(i => i.Type, Cancel);
        Assert.Equal((true, 2, 31), (items["jackett"].Enabled, items["jackett"].RequiredGroupId, items["jackett"].Order));
        Assert.Equal((true, 1, 5), (items["prowlarr"].Enabled, items["prowlarr"].RequiredGroupId, items["prowlarr"].Order));
        Assert.Equal((true, 28), (items["octoprint"].Enabled, items["octoprint"].Order));

        // Organizr's capitalised Prowlarr keys (a casing slip in its defaults) stay in the bag; the keys never reach a section.
        var unmapped = await store.GetAsync<Dictionary<string, JsonNode?>>(SettingsMap.UnmappedSection, Cancel);
        Assert.Contains("ProwlarrURL", unmapped.Keys);
        Assert.DoesNotContain("prowlarrURL", unmapped.Keys);
        var allSettings = string.Join('\n', await read.ServiceProvider.GetRequiredService<HomePortDb>().Settings.Select(s => s.Json).ToListAsync(Cancel));
        Assert.DoesNotContain("importkey", allSettings, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_config_api_masks_the_keys_binds_them_to_their_urls_and_keeps_downloads_an_admins_choice()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.Admin));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.CoAdmin));

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal(10_000, config.GetProperty("homepageOctoprintRefresh").GetInt32());
        Assert.Equal("Octoprint", config.GetProperty("octoprintHeader").GetString());
        Assert.False(config.GetProperty("homepageJackettBackholeDownload").GetBoolean());
        Assert.Equal(43, config.GetProperty("homepageOrderProwlarr").GetInt32());

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new
        {
            jackettURL = "http://jackett.example.test", jackettToken = "fakeconfigjackett", prowlarrURL = "http://prowlarr.example.test",
            prowlarrToken = "fakeconfigprowlarr", octoprintURL = "http://octopi.example.test", octoprintToken = "FAKECONFIGOCTO",
            homepageProwlarrBackholeDownload = true,
        })).AssertSuccess("Config items updated");
        config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        foreach (var key in new[] { "jackettToken", "prowlarrToken", "octoprintToken" })
        {
            Assert.Equal("***Secure***", config.GetProperty(key).GetString());
        }

        Assert.True(config.GetProperty("homepageProwlarrBackholeDownload").GetBoolean());
        var launch = (await CompatCalls.GetAsync(admin, "/api/v2/launch")).Data.GetProperty("settings").GetProperty("homepage");
        Assert.True(launch.GetProperty("prowlarr").GetProperty("homepageProwlarrBackholeDownload").GetBoolean());

        foreach (var (url, token) in new[] { ("jackettURL", "jackettToken"), ("prowlarrURL", "prowlarrToken"), ("octoprintURL", "octoprintToken") })
        {
            (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [url] = "http://evil.example.test" }))
                .AssertError(HttpStatusCode.UnprocessableEntity, $"Send {token} again: with these changes it would go to another address or with a weaker certificate check.");
        }

        foreach (var key in new[] { "jackettURL", "homepageJackettBackholeDownload", "prowlarrDisableCertCheck", "octoprintToken" })
        {
            (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new JsonObject { [key] = "x" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { homepageJackettEnabled = true, homepageOrderJackett = 3 })).AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task The_homepage_renders_the_cards_and_their_settings_pages_are_for_co_admins()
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
            var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
            await store.SaveAsync(IndexerApp.Jackett.Section, new IndexerSettings { Url = "http://jackett.example.test" }, Cancel);
            await store.SaveAsync(IndexerApp.Prowlarr.Section, new IndexerSettings { Url = "http://prowlarr.example.test" }, Cancel);
            await store.SaveAsync(OctoPrintSettings.Section, new OctoPrintSettings { Url = "http://octopi.example.test", RefreshMs = 15_000 }, Cancel);
            await secrets.SetAsync(IndexerApp.Jackett.ApiKeySecret, "fakepagejackettkey", Cancel);
            await secrets.SetAsync(IndexerApp.Prowlarr.ApiKeySecret, "fakepageprowlarrkey", Cancel);
            await secrets.SetAsync(OctoPrintSettings.ApiKeySecret, "FAKEPAGEOCTOKEY", Cancel);
        }

        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("page"), GroupLevels.User));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("page"), GroupLevels.CoAdmin));

        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        foreach (var type in Types)
        {
            Assert.Contains($"data-hp-widget=\"{type}\"", home, StringComparison.Ordinal);
        }

        Assert.Contains("data-hp-interval=\"15000\"", home, StringComparison.Ordinal);
        Assert.Contains("js/widgets/indexers", home, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Search Jackett&#x27;s indexers\"", home, StringComparison.Ordinal);
        Assert.DoesNotContain("fakepage", home, StringComparison.OrdinalIgnoreCase);
        foreach (var path in Types.Select(type => "/admin/homepage/" + type))
        {
            using var page = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Cancel);
            using var refused = await user.GetAsync(new Uri(path, UriKind.Relative), Cancel);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.DoesNotContain("fakepage", await page.Content.ReadAsStringAsync(Cancel), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == path).Group);
        }
    }

    [Fact]
    public async Task Only_admins_save_the_indexer_settings_and_the_key_stays_with_its_address()
    {
        using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var secrets = services.GetRequiredService<SecretStore>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);
        var app = IndexerApp.Jackett;

        Assert.Null(await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = "http://jackett.example.test/" }, "fakeadminkey", Cancel));
        Assert.Equal(IndexerAdmin.AdminsOnly,
            (await IndexerAdmin.SaveAsync(services, app, coAdmin, new IndexerSettings { Url = "http://jackett.example.test", BlackholeDownload = true }, null, Cancel))?.Message);
        Assert.Equal((false, IndexerAdmin.AdminsOnly), await IndexerAdmin.TestAsync(services, app, coAdmin, new IndexerSettings(), null, Cancel));
        Assert.Equal(IndexerAdmin.ReenterApiKey,
            (await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = "http://elsewhere.example.test" }, SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(IndexerAdmin.ReenterApiKey,
            (await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = "https://jackett.example.test", DisableCertCheck = true }, SecretStore.Masked, Cancel))?.Message);
        // Same address (a trailing slash and spaces don't matter): the stored key stays.
        Assert.Null(await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = " http://jackett.example.test ", BlackholeDownload = true }, SecretStore.Masked, Cancel));
        Assert.NotNull(await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = "ftp://jackett.example.test" }, "x", Cancel));

        var saved = await services.GetRequiredService<SettingsStore>().GetAsync<IndexerSettings>(app.Section, Cancel);
        Assert.Equal(("http://jackett.example.test", true), (saved.Url, saved.BlackholeDownload));
        Assert.Equal("fakeadminkey", await secrets.GetAsync(app.ApiKeySecret, Cancel));
        Assert.Equal(2, (await factory.AuditAsync("homepage.update")).Count);

        // The refresh interval is set at the top of the page on its own; saving the form never changes it.
        saved.RefreshMs = 120_000;
        await services.GetRequiredService<SettingsStore>().SaveAsync(app.Section, saved, Cancel);
        Assert.Null(await IndexerAdmin.SaveAsync(services, app, admin, new IndexerSettings { Url = saved.Url, RefreshMs = 5_000 }, SecretStore.Masked, Cancel));
        Assert.Equal(120_000, (await services.GetRequiredService<SettingsStore>().GetAsync<IndexerSettings>(app.Section, Cancel)).RefreshMs);
    }
}
