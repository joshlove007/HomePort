using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Transmission;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Deluge;
using HomePort.Web.Homepage.Widgets.Downloaders;
using HomePort.Web.Homepage.Widgets.Sabnzbd;
using HomePort.Web.Homepage.Widgets.Transmission;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Downloaders;

/// <summary>The download clients' settings pages, the importer's mapping and the config API.</summary>
public sealed class DownloaderSettingsTests : IDisposable
{
    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    /// <summary>A signed-in caller as an open admin page knows them (with their session).</summary>
    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _app.Factory.AddUserAsync(CompatCalls.Unique("dl-admin"), groupId);
        (await _app.Factory.SignedInClientAsync(user)).Dispose();
        var session = await _app.Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task<AdminResult> SaveAsync(DownloaderApp app, CurrentUser caller, DownloaderSettings form, string? secret) =>
        InScopeAsync(async s => new AdminResult((await DownloaderAdmin.SaveAsync(s, app, caller, form, secret, Cancel))?.Message));

    private Task<DownloaderSettings> StoredAsync(DownloaderApp app) => InScopeAsync(s => app.ReadSettings(s.GetRequiredService<SettingsStore>(), Cancel));

    private Task<string?> SecretAsync(string name) => InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(name, Cancel));

    private sealed record AdminResult(string? Error);

    private static TransmissionSettings Transmission(Action<TransmissionSettings>? change = null)
    {
        var settings = new TransmissionSettings { Url = FakeTransmission.BaseUrl, Username = FakeTransmission.Username, DisableCertCheck = false };
        change?.Invoke(settings);
        return settings;
    }

    [Fact]
    public async Task Admins_retype_the_password_to_move_it_and_co_admins_only_change_the_card()
    {
        await _app.SetUpAsync("transmission", Transmission(), TransmissionSettings.PasswordSecret, FakeTransmission.Password);
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        var app = TransmissionWidget.App;
        var reenter = DownloaderAdmin.ReenterSecret(app);

        Assert.Equal(reenter, (await SaveAsync(app, admin, Transmission(s => s.Url = "http://elsewhere.test"), SecretStore.Masked)).Error);
        Assert.Equal(reenter, (await SaveAsync(app, admin, Transmission(s => s.DisableCertCheck = true), null)).Error);
        Assert.NotNull((await SaveAsync(app, admin, Transmission(s => s.Url = "http://a.test,http://b.test"), "x")).Error);
        Assert.NotNull((await SaveAsync(app, admin, Transmission(s => s.RefreshMs = 1000), SecretStore.Masked)).Error);

        // A co-admin's connection changes and password are ignored; the card options apply.
        Assert.Null((await SaveAsync(app, coAdmin, Transmission(s => { s.Url = "http://attacker.test"; s.DisableCertCheck = true; s.HideSeeding = true; }), "stolen")).Error);
        var afterCoAdmin = (TransmissionSettings)await StoredAsync(app);
        Assert.Equal((FakeTransmission.BaseUrl, false, true), (afterCoAdmin.Url, afterCoAdmin.DisableCertCheck, afterCoAdmin.HideSeeding));
        Assert.Equal(FakeTransmission.Password, await SecretAsync(TransmissionSettings.PasswordSecret));

        Assert.Null((await SaveAsync(app, admin, Transmission(s => { s.Url = "http://moved.test/"; s.Username = " new-user "; s.Combine = true; }), "retyped-synthetic")).Error);
        var afterAdmin = (TransmissionSettings)await StoredAsync(app);
        Assert.Equal(("http://moved.test/", "new-user", true, false), (afterAdmin.Url, afterAdmin.Username, afterAdmin.Combine, afterAdmin.HideSeeding));
        Assert.Equal("retyped-synthetic", await SecretAsync(TransmissionSettings.PasswordSecret));
        Assert.Equal(2, (await _app.Factory.AuditAsync("homepage.update")).Count);
    }

    [Fact]
    public async Task A_stored_url_list_keeps_the_key_only_for_its_first_address()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl + "/q,/../p" }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        var admin = await CallerAsync(GroupLevels.Admin);

        // The whole list would normalize to .../p, but the client sends the key to .../q.
        Assert.Equal(DownloaderAdmin.ReenterSecret(SabnzbdWidget.App),
            (await SaveAsync(SabnzbdWidget.App, admin, new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl + "/p" }, SecretStore.Masked)).Error);
        Assert.False(DownloaderAdmin.MayKeepSecret(new SabnzbdSettings { Url = "http://a.test/p" }, new SabnzbdSettings { Url = "http://a.test/q,/../p" }));
        Assert.True(DownloaderAdmin.MayKeepSecret(new SabnzbdSettings { Url = "http://a.test/q,/../p" }, new SabnzbdSettings { Url = "http://a.test/q/" }));
        Assert.Null((await SaveAsync(SabnzbdWidget.App, admin, new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl + "/q" }, SecretStore.Masked)).Error);
    }

    [Fact]
    public async Task An_imported_url_list_saves_and_tests_unchanged_with_its_first_address()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = $"{FakeSabnzbd.BaseUrl}, http://sab2.test:8080" },
            SabnzbdSettings.ApiKeySecret, $"{FakeSabnzbd.ApiKey},second-synthetic-key");
        var admin = await CallerAsync(GroupLevels.Admin);
        var app = SabnzbdWidget.App;

        var form = DownloaderAdmin.FormOf(await StoredAsync(app));
        var test = await InScopeAsync(s => DownloaderAdmin.TestAsync(s, app, admin, form, SecretStore.Masked, Cancel));

        Assert.Equal(FakeSabnzbd.BaseUrl, form.Url);
        Assert.True(test.Ok, test.Message);
        Assert.Null((await SaveAsync(app, admin, form, SecretStore.Masked)).Error);
        Assert.Equal(FakeSabnzbd.BaseUrl, (await StoredAsync(app)).Url);
        Assert.Equal($"{FakeSabnzbd.ApiKey},second-synthetic-key", await SecretAsync(SabnzbdSettings.ApiKeySecret));
    }

    [Fact]
    public async Task Saving_keeps_the_imported_pass_through_settings_and_tightening_the_check_keeps_the_key()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl, DisableCertCheck = true, SocksEnabled = true, SocksGroupId = 3 },
            SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        var admin = await CallerAsync(GroupLevels.Admin);

        Assert.Null((await SaveAsync(SabnzbdWidget.App, admin, new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl + "/", UseCustomCertificate = true }, SecretStore.Masked)).Error);

        var stored = (SabnzbdSettings)await StoredAsync(SabnzbdWidget.App);
        Assert.Equal((true, 3, false, true), (stored.SocksEnabled, stored.SocksGroupId, stored.DisableCertCheck, stored.UseCustomCertificate));
        Assert.Equal(FakeSabnzbd.ApiKey, await SecretAsync(SabnzbdSettings.ApiKeySecret));
    }

    [Fact]
    public async Task The_test_is_for_admins_and_uses_the_stored_password_only_for_the_saved_connection()
    {
        await _app.SetUpAsync("deluge", new DelugeSettings { Url = FakeDeluge.BaseUrl }, DelugeSettings.PasswordSecret, FakeDeluge.Password);
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        Task<(bool Ok, string Message)> TestAsync(CurrentUser caller, DelugeSettings form, string? password) =>
            InScopeAsync(s => DownloaderAdmin.TestAsync(s, DelugeWidget.App, caller, form, password, Cancel));

        Assert.Equal((false, DownloaderAdmin.AdminsOnly), await TestAsync(coAdmin, new DelugeSettings { Url = FakeDeluge.BaseUrl }, SecretStore.Masked));
        Assert.Equal((false, DownloaderAdmin.ReenterSecret(DelugeWidget.App)), await TestAsync(admin, new DelugeSettings { Url = "http://elsewhere.test" }, SecretStore.Masked));
        Assert.Empty(_app.Deluge.Requests);

        Assert.Equal((true, "Connected. Deluge has 3 torrent(s) in its queue."), await TestAsync(admin, new DelugeSettings { Url = FakeDeluge.BaseUrl }, SecretStore.Masked));
        Assert.Equal((false, "Deluge didn't accept the password."), await TestAsync(admin, new DelugeSettings { Url = FakeDeluge.BaseUrl }, "wrong-synthetic"));
        _app.Deluge.Down = true;
        Assert.Equal((false, "Deluge couldn't be reached. Check the URL and the certificate options."), await TestAsync(admin, new DelugeSettings { Url = FakeDeluge.BaseUrl }, SecretStore.Masked));
    }

    [Theory]
    [InlineData("/admin/homepage/sabnzbd", "SABnzbd")]
    [InlineData("/admin/homepage/nzbget", "NZBGet")]
    [InlineData("/admin/homepage/transmission", "Transmission")]
    [InlineData("/admin/homepage/deluge", "Deluge")]
    public async Task The_settings_pages_are_for_co_admins_and_never_show_the_credential(string path, string title)
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        using var user = await _app.UserAsync();

        using var page = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(path, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain(FakeSabnzbd.ApiKey, await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == path && i.Title == title).Group);
    }

    [Fact]
    public async Task The_homepage_renders_the_cards_with_the_button_script()
    {
        await _app.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl, RefreshMs = 15_000 }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        await _app.SetUpAsync("deluge", new DelugeSettings { Url = FakeDeluge.BaseUrl }, DelugeSettings.PasswordSecret, FakeDeluge.Password);
        using var user = await _app.UserAsync();

        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("data-hp-widget=\"sabnzbd\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"deluge\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"15000\"", page, StringComparison.Ordinal);
        Assert.Contains("data-dl-action=\"pause\"", page, StringComparison.Ordinal);
        Assert.Contains("js/widgets/downloaders", page, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSabnzbd.ApiKey, page, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeDeluge.Password, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_import_maps_the_keys_secrets_and_items()
    {
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'unsortedTabs' => 'bottom',", $"""
            'unsortedTabs' => 'bottom',
            	'sabnzbdURL' => 'http://sab.example.test:8080',
            	'sabnzbdToken' => 'fake-sab-api-key',
            	'sabnzbdRefresh' => '30000',
            	'homepageSabnzbdEnabled' => true,
            	'homepageSabnzbdAuth' => '2',
            	'homepageOrdersabnzbd' => '12',
            	'nzbgetUsername' => 'fake-nzbget-user',
            	'nzbgetPassword' => '{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-nzbget-password")}',
            	'transmissionHideSeeding' => 'true',
            	'delugeHideStatus' => false,
            """);
        await using var scope = _app.Factory.Services.CreateAsyncScope();

        await ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider)
            .ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, _app.Factory.DataPath, null, Cancel);

        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var sab = await store.GetAsync<SabnzbdSettings>(SabnzbdSettings.Section, Cancel);
        Assert.Equal(("http://sab.example.test:8080", 30_000), (sab.Url, sab.RefreshMs));
        Assert.Equal("fake-nzbget-user", (await store.GetAsync<NzbgetSettings>(NzbgetSettings.Section, Cancel)).Username);
        Assert.True((await store.GetAsync<NzbgetSettings>(NzbgetSettings.Section, Cancel)).UseCustomCertificate);
        var transmission = await store.GetAsync<TransmissionSettings>(TransmissionSettings.Section, Cancel);
        Assert.True(transmission.HideSeeding && transmission.DisableCertCheck);
        Assert.False((await store.GetAsync<DelugeSettings>(DelugeSettings.Section, Cancel)).HideStatus);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal("fake-sab-api-key", await secrets.GetAsync(SabnzbdSettings.ApiKeySecret, Cancel));
        Assert.Equal("fake-nzbget-password", await secrets.GetAsync(NzbgetSettings.PasswordSecret, Cancel));
        var item = await scope.ServiceProvider.GetRequiredService<HomePortDb>().HomepageItems.SingleAsync(i => i.Type == "sabnzbd", Cancel);
        Assert.Equal((true, 12, GroupLevels.SuperUser), (item.Enabled, item.Order, item.RequiredGroupId));
    }

    [Fact]
    public async Task The_config_api_reads_the_defaults_homeport_runs_with_and_masks_the_credentials()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal(SecretStore.Masked, config.GetProperty("sabnzbdToken").GetString());
        Assert.Equal(string.Empty, config.GetProperty("delugePassword").GetString());
        Assert.True(config.GetProperty("nzbgetUseCustomCertificate").GetBoolean());
        Assert.True(config.GetProperty("transmissionDisableCertCheck").GetBoolean());
        Assert.True(config.GetProperty("delugeHideStatus").GetBoolean());
        Assert.Equal(60_000, config.GetProperty("delugeRefresh").GetInt32());
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { delugeURL = "http://deluge.example.test" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["sabnzbdURL"] = "http://evil.example.test" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send sabnzbdToken again: with these changes it would go to another address or with a weaker certificate check.");
        // A read and save-back changes nothing.
        var all = JsonNode.Parse(config.GetRawText())!.AsObject();
        var mine = new JsonObject(all.Where(p => p.Key.StartsWith("sabnzbd", StringComparison.Ordinal) || p.Key.StartsWith("deluge", StringComparison.Ordinal))
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        (await CompatCalls.PutAsync(admin, "/api/v2/config", mine)).AssertSuccess("Config items updated");
        Assert.Equal(FakeSabnzbd.ApiKey, await SecretAsync(SabnzbdSettings.ApiKeySecret));
        Assert.Equal(JsonSerializer.Serialize(config), JsonSerializer.Serialize((await CompatCalls.GetAsync(admin, "/api/v2/config")).Data));
    }
}
