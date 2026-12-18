using System.Text.Json;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Ombi;
using HomePort.Integrations.Seerr;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Requests;

public sealed class RequestWidgetImportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Importing_maps_the_request_widgets_settings_secrets_and_cards()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var config = await File.ReadAllTextAsync(organizr.ConfigPath, Cancel);
        var end = config.LastIndexOf("];", StringComparison.Ordinal);
        await File.WriteAllTextAsync(organizr.ConfigPath, config[..end] + """
            	'homepageOmbiEnabled' => 'true',
            	'homepageOmbiAuth' => '3',
            	'homepageOrderombi' => '7',
            	'homepageOmbiRequestAuth' => '4',
            	'ombiURL' => 'http://ombi.example.test',
            	'ombiToken' => 'fake-ombi-token',
            	'ombiLimit' => '20',
            	'ombiTvDefault' => 'first',
            	'ombiDefaultFilterDenied' => false,
            	'homepageOverseerrEnabled' => true,
            	'overseerrURL' => 'http://seerr.example.test',
            	'overseerrToken' => 'fake-seerr-token',
            	'overseerrLimitUser' => 'true',
            	'overseerrPrefer4K' => true,
            	'overseerrRefresh' => '120000',
            ];
            """, Cancel);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ActivatorUtilities.CreateInstance<OrganizrImport>(services)
            .ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, new ImportOptions(), Cancel);

        var db = services.GetRequiredService<HomePortDb>();
        var items = await db.HomepageItems.Where(i => i.Type == "ombi" || i.Type == "overseerr").OrderBy(i => i.Type).ToListAsync(Cancel);
        Assert.Equal([("ombi", true, 3, 7), ("overseerr", true, 1, 39)], items.Select(i => (i.Type, i.Enabled, i.RequiredGroupId, i.Order)));

        var store = services.GetRequiredService<SettingsStore>();
        var ombi = await store.GetAsync<OmbiSettings>(OmbiSettings.Section, Cancel);
        Assert.Equal(("http://ombi.example.test", 4, 20, "first", false, true), (ombi.Url, ombi.RequestGroupId, ombi.Limit, ombi.TvDefault, ombi.DefaultFilterDenied, ombi.DefaultFilterApproved));
        var seerr = await store.GetAsync<OverseerrSettings>(OverseerrSettings.Section, Cancel);
        Assert.Equal((true, true, 120000, 50), (seerr.LimitUser, seerr.Prefer4k, seerr.RefreshMs, seerr.Limit));
        Assert.Equal("http://seerr.example.test", (await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, Cancel)).Url);

        var secrets = services.GetRequiredService<SecretStore>();
        Assert.Equal("fake-ombi-token", await secrets.GetAsync(OmbiSettings.ApiKeySecret, Cancel));
        Assert.Equal("fake-seerr-token", await secrets.GetAsync(SeerrSsoSettings.ApiKeySecret, Cancel));
        Assert.Null(await secrets.GetAsync("unmapped.ombiToken", Cancel));
        var unmapped = (await db.Settings.SingleAsync(s => s.Name == SettingsMap.UnmappedSection, Cancel)).Json;
        Assert.DoesNotContain("ombi", unmapped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overseerrLimitUser", unmapped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_config_api_reads_what_the_widgets_run_with_and_masks_the_ombi_key()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync(CompatCalls.Unique("cfg"), GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);

        (await CompatCalls.PutAsync(client, "/api/v2/config", new { ombiURL = "http://ombi.example.test", ombiToken = "synthetic-ombi-token", overseerrLimit = 25 }))
            .AssertSuccess("Config items updated");
        var config = (await CompatCalls.GetAsync(client, "/api/v2/config")).Data;

        Assert.Equal("***Secure***", config.GetProperty("ombiToken").GetString());
        Assert.Equal(25, config.GetProperty("overseerrLimit").GetInt32());
        Assert.Equal(50, config.GetProperty("ombiLimit").GetInt32());
        Assert.Equal(1, config.GetProperty("homepageOmbiRequestAuth").GetInt32());
        Assert.True(config.GetProperty("ombiDefaultFilterApproved").GetBoolean());
        Assert.Equal(JsonValueKind.False, config.GetProperty("homepageOverseerrEnabled").ValueKind);
        Assert.DoesNotContain("synthetic-ombi-token", config.GetRawText(), StringComparison.Ordinal);
    }
}
