using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.AdGuard;
using HomePort.Integrations.Pihole;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.DnsWidgets;

/// <summary>The Pi-hole and AdGuard Home keys through the importer and <c>/api/v2/config</c>.</summary>
public sealed class DnsConfigTests : IDisposable
{
    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private async Task<HttpClient> SignedInAsync(int groupId) => await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("dns"), groupId));

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    [Fact]
    public async Task An_organizr_import_brings_the_widgets_their_settings_and_secrets()
    {
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", $"""
            'title' => 'Test Portal',
            'homepagePiholeEnabled' => 'true',
            'homepagePiholeAuth' => '3',
            'homepageOrderPihole' => '7',
            'piholeURL' => 'http://pi1.example.test, http://pi2.example.test',
            'piholeToken' => 'fake-pi-one,fake-pi-two',
            'piholeHeaderToggle' => false,
            'homepagePiholeRefresh' => '20000',
            'homepageAdGuardEnabled' => true,
            'adguardURL' => 'https://adguard.example.test',
            'adGuardUsername' => 'fake-admin',
            'adGuardPassword' => '{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-adguard-password")}',
            'adguardDomainListToggle' => 'true',
            """);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, _factory.DataPath, null, Cancel);
        }

        var pihole = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<PiholeSettings>(PiholeSettings.Section, Cancel));
        Assert.Equal(("http://pi1.example.test, http://pi2.example.test", false, 20000, true), (pihole.Url, pihole.HeaderToggle, pihole.RefreshMs, pihole.ShowTopBlocked));
        Assert.Equal(2, pihole.Servers()!.Count);
        var adguard = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<AdGuardSettings>(AdGuardSettings.Section, Cancel));
        Assert.Equal(("https://adguard.example.test", "fake-admin", true, true, 10000), (adguard.Url, adguard.Username, adguard.DomainListToggle, adguard.QueriesToggle, adguard.RefreshMs));
        Assert.Equal("fake-pi-one,fake-pi-two", await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, Cancel)));
        Assert.Equal("fake-adguard-password", await InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(AdGuardSettings.PasswordSecret, Cancel)));

        var items = await _factory.QueryAsync(db => db.HomepageItems.Where(i => i.Type == "pihole" || i.Type == "adguard").OrderBy(i => i.Type).ToListAsync(Cancel));
        Assert.Equal([("adguard", true, 42, 1), ("pihole", true, 7, 3)], items.Select(i => (i.Type, i.Enabled, i.Order, i.RequiredGroupId)));
        var unmapped = await _factory.QueryAsync(db => db.Settings.Where(s => s.Name == SettingsMap.UnmappedSection).Select(s => s.Json).SingleAsync(Cancel));
        Assert.DoesNotContain("pihole", unmapped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("adguard", unmapped, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_config_reports_what_homeport_runs_with_and_masks_the_secrets()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        await InScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(PiholeSettings.TokenSecret, "synthetic-pi-secret", Cancel);
            return 0;
        });

        var config = (await GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal("***Secure***", config.GetProperty("piholeToken").GetString());
        Assert.Equal(string.Empty, config.GetProperty("adGuardPassword").GetString());
        Assert.True(config.GetProperty("piholeHeaderToggle").GetBoolean());
        Assert.Equal(10000, config.GetProperty("homepagePiholeRefresh").GetInt32());
        Assert.False(config.GetProperty("adguardDomainListToggle").GetBoolean());
        Assert.True(config.GetProperty("adguardProcessingToggle").GetBoolean());
        Assert.False(config.GetProperty("homepageAdGuardEnabled").GetBoolean());
        Assert.Equal(1, config.GetProperty("homepagePiholeAuth").GetInt32());
        Assert.DoesNotContain("synthetic-pi-secret", config.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("piholeURL", "piholeToken")]
    [InlineData("adguardURL", "adGuardPassword")]
    public async Task A_stored_credential_only_follows_a_new_url_when_its_sent_again(string urlKey, string secretKey)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://old.example.test", [secretKey] = "synthetic-original" })).AssertSuccess("Config items updated");

        (await PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://evil.example.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.");
        (await PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://old.example.test/ " })).AssertSuccess("Config items updated");
        (await PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://new.example.test", [secretKey] = "synthetic-retyped" })).AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task A_pi_hole_list_only_keeps_its_passwords_while_it_stays_the_same_text()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await PutAsync(admin, "/api/v2/config", new JsonObject { ["piholeURL"] = "http://a.test,http://b.test", ["piholeToken"] = "one,two" })).AssertSuccess("Config items updated");

        (await PutAsync(admin, "/api/v2/config", new JsonObject { ["piholeURL"] = "http://b.test,http://a.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send piholeToken again: with these changes it would go to another address or with a weaker certificate check.");
        (await PutAsync(admin, "/api/v2/config", new JsonObject { ["piholeURL"] = "http://a.test,http://b.test" })).AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task The_homepage_renders_both_cards_with_their_refresh_intervals()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "pihole", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User });
            db.HomepageItems.Add(new HomepageItem { Type = "adguard", Enabled = true, Order = 2, RequiredGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        await InScopeAsync(async s =>
        {
            var settings = s.GetRequiredService<SettingsStore>();
            await settings.SaveAsync(PiholeSettings.Section, new PiholeSettings { Url = "http://pi.example.test" }, Cancel);
            await settings.SaveAsync(AdGuardSettings.Section, new AdGuardSettings { Url = "http://adguard.example.test", RefreshMs = 30_000 }, Cancel);
            return 0;
        });
        using var user = await SignedInAsync(GroupLevels.User);

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Matches("data-hp-widget=\"pihole\"[^>]*data-hp-interval=\"10000\"|data-hp-interval=\"10000\"[^>]*data-hp-widget=\"pihole\"", page);
        Assert.Matches("data-hp-widget=\"adguard\"[^>]*data-hp-interval=\"30000\"|data-hp-interval=\"30000\"[^>]*data-hp-widget=\"adguard\"", page);
        Assert.Contains("data-hp-list=\"blocks\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-list=\"topBlocked\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Co_admins_change_the_card_options_but_not_the_connection()
    {
        using var coAdmin = await SignedInAsync(GroupLevels.CoAdmin);

        (await PutAsync(coAdmin, "/api/v2/config", new JsonObject
        {
            ["piholeHeaderToggle"] = false, ["homepagePiholeCombine"] = true, ["adguardDomainListToggle"] = true,
            ["homepageAdGuardRefresh"] = 30000, ["homepagePiholeEnabled"] = true,
        })).AssertSuccess("Config items updated");
        foreach (var key in new[] { "piholeURL", "piholeToken", "adguardURL", "adGuardUsername", "adGuardPassword" })
        {
            (await PutAsync(coAdmin, "/api/v2/config", new JsonObject { [key] = "x" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        var adguard = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<AdGuardSettings>(AdGuardSettings.Section, Cancel));
        Assert.Equal((true, 30000, string.Empty), (adguard.DomainListToggle, adguard.RefreshMs, adguard.Url));
    }
}
