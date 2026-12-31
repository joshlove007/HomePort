using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.JDownloader;
using HomePort.Integrations.RTorrent;
using HomePort.Integrations.UTorrent;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Downloaders;
using HomePort.Web.Homepage.Widgets.RTorrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Downloaders;

/// <summary>rTorrent, uTorrent and JDownloader: the gate, the settings pages, the importer's mapping and the config API.</summary>
public sealed class MoreDownloaderSettingsTests : IDisposable
{
    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    public static TheoryData<string, string, string> Apps => new()
    {
        { "rtorrent", "homepagerTorrentEnabled", "rTorrentURL" },
        { "utorrent", "homepageuTorrentEnabled", "uTorrentURL" },
        { "jdownloader", "homepageJdownloaderEnabled", "jdownloaderURL" },
    };

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task The_routes_run_the_gate_in_order_without_calling_the_app(string type, string enabledKey, string urlKey)
    {
        var path = $"/api/v2/homepage/{type}/queue";
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, path)).AssertError(HttpStatusCode.Conflict, $"{enabledKey} module is not enabled");

        await _app.SetUpAsync(type, new { url = "" }, $"homepage.{type}.password", null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        (await CompatCalls.GetAsync(user, path)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Equal(HttpStatusCode.Forbidden, (await DownloaderTestApp.DataAsync(user, type)).Status);
        (await CompatCalls.GetAsync(power, path)).AssertError(HttpStatusCode.UnprocessableEntity, $"{urlKey} was not supplied");
        Assert.Empty(_app.RTorrent.Requests.Concat(_app.UTorrent.Requests).Concat(_app.JDownloader.Requests));
    }

    [Fact]
    public async Task Rtorrents_card_options_are_for_co_admins_and_its_xml_rpc_address_needs_the_password_again()
    {
        await _app.SetUpAsync("rtorrent", new RTorrentSettings { Url = FakeRTorrent.BaseUrl, Username = FakeRTorrent.Username }, RTorrentSettings.PasswordSecret, FakeRTorrent.Password);
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        var app = RTorrentWidget.App;
        RTorrentSettings Form(Action<RTorrentSettings> change)
        {
            var form = new RTorrentSettings { Url = FakeRTorrent.BaseUrl, Username = FakeRTorrent.Username };
            change(form);
            return form;
        }

        Assert.Null(await SaveAsync(app, coAdmin, Form(s => { s.UrlOverride = "http://attacker.test/RPC2"; s.SortOrder = "sized"; s.IgnoreLabel = " tv "; s.Limit = 50; }), "stolen"));
        var stored = (RTorrentSettings)await StoredAsync(app);
        Assert.Equal((string.Empty, "sized", "tv", 50), (stored.UrlOverride, stored.SortOrder, stored.IgnoreLabel, stored.Limit));
        Assert.Equal(FakeRTorrent.Password, await SecretAsync(RTorrentSettings.PasswordSecret));

        Assert.Equal(DownloaderAdmin.ReenterSecret(app), await SaveAsync(app, admin, Form(s => s.UrlOverride = "http://elsewhere.test/RPC2"), SecretStore.Masked));
        Assert.NotNull(await SaveAsync(app, admin, Form(s => s.UrlOverride = "not a url, really"), SecretStore.Masked));
        Assert.NotNull(await SaveAsync(app, coAdmin, Form(s => s.SortOrder = "random"), SecretStore.Masked));
        Assert.NotNull(await SaveAsync(app, coAdmin, Form(s => s.Limit = -1), SecretStore.Masked));
        Assert.Null(await SaveAsync(app, admin, Form(s => s.UrlOverride = FakeRTorrent.BaseUrl + "/RPC2"), "retyped-synthetic"));
        Assert.Equal(FakeRTorrent.BaseUrl + "/RPC2", ((RTorrentSettings)await StoredAsync(app)).UrlOverride);
        Assert.Equal("retyped-synthetic", await SecretAsync(RTorrentSettings.PasswordSecret));

        // The same host with another path or query is another request URI: the password has to be typed again.
        Assert.Equal(DownloaderAdmin.ReenterSecret(app), await SaveAsync(app, admin, Form(s => s.UrlOverride = FakeRTorrent.BaseUrl + "/RPC2/"), SecretStore.Masked));
        Assert.Equal(DownloaderAdmin.ReenterSecret(app), await SaveAsync(app, admin, Form(s => s.UrlOverride = FakeRTorrent.BaseUrl + "/RPC2?x=1"), SecretStore.Masked));
        var test = await InScopeAsync(s => DownloaderAdmin.TestAsync(s, app, admin, Form(s => s.UrlOverride = FakeRTorrent.BaseUrl + "/other"), SecretStore.Masked, Cancel));
        Assert.Equal((false, DownloaderAdmin.ReenterSecret(app)), test);
        Assert.Null(await SaveAsync(app, admin, Form(s => s.UrlOverride = FakeRTorrent.BaseUrl + "/RPC2"), SecretStore.Masked));
    }

    [Fact]
    public void An_imported_sort_order_the_page_doesnt_offer_opens_as_its_default_and_a_limit_of_0_stays()
    {
        var form = (RTorrentSettings)DownloaderAdmin.FormOf(new RTorrentSettings { SortOrder = "addeda", Limit = 0 });
        var labels = (RTorrentSettings)DownloaderAdmin.FormOf(new RTorrentSettings { SortOrder = "labeld", Limit = 5000 });
        var upper = (RTorrentSettings)DownloaderAdmin.FormOf(new RTorrentSettings { SortOrder = " DATED " });

        Assert.Equal((RTorrentSettings.DefaultSortOrder, 0), (form.SortOrder, form.Limit));
        Assert.Null(DownloaderAdmin.Validate(RTorrentWidget.App, form));
        Assert.Equal(("labeld", 5000), (labels.SortOrder, labels.Limit));
        Assert.Null(DownloaderAdmin.Validate(RTorrentWidget.App, labels));
        Assert.Equal("dated", upper.SortOrder);
    }

    [Theory]
    [InlineData("http://rt.test/rutorrent/plugins/httprpc/action.php", "", "http://rt.test/rutorrent/plugins/httprpc/action.php", false)]
    [InlineData("http://rt.test/", "/RPC2", "http://rt.test/RPC2", false)]
    [InlineData("rt.test/rutorrent", "/plugins/httprpc/action.php?mode=xmlrpc", "rt.test/rutorrent/plugins/httprpc/action.php?mode=xmlrpc", false)]
    [InlineData("http://rt.test", "http://other.test/RPC2", "http://other.test/RPC2", false)]
    [InlineData("http://rt.test", "", "", false)]
    [InlineData("", "/RPC2", "/RPC2", true)]
    [InlineData("http://user:pw@rt.test/action.php", "", "", true)]
    public void An_imported_php_url_or_path_only_override_becomes_the_full_xml_rpc_address(string url, string urlOverride, string expected, bool warns)
    {
        var section = new JsonObject { ["url"] = url, ["urlOverride"] = urlOverride };

        var warning = SettingsMap.MapRTorrentEndpoint(section);

        Assert.Equal(expected, section["urlOverride"]!.GetValue<string>());
        Assert.Equal(warns, warning is not null);
        Assert.DoesNotContain("pw@", warning ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(url, section["url"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/admin/homepage/rtorrent", "rTorrent", "XML-RPC address")]
    [InlineData("/admin/homepage/utorrent", "uTorrent", "User name")]
    [InlineData("/admin/homepage/jdownloader", "JDownloader", "MyJD-API bridge")]
    public async Task The_settings_pages_are_for_co_admins_and_never_show_the_credential(string path, string title, string text)
    {
        await _app.SetUpAsync("rtorrent", new RTorrentSettings { Url = FakeRTorrent.BaseUrl }, RTorrentSettings.PasswordSecret, FakeRTorrent.Password);
        await _app.SetUpAsync("utorrent", new UTorrentSettings { Url = FakeUTorrent.BaseUrl }, UTorrentSettings.PasswordSecret, FakeUTorrent.Password);
        await _app.SetUpAsync("jdownloader", new JDownloaderSettings { Url = FakeJDownloader.BaseUrl }, JDownloaderSettings.PasswordSecret, FakeJDownloader.Password);
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);
        using var user = await _app.UserAsync();

        using var page = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(path, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        Assert.Contains(text, html, StringComparison.Ordinal);
        foreach (var secret in new[] { FakeRTorrent.Password, FakeUTorrent.Password, FakeJDownloader.Password })
        {
            Assert.DoesNotContain(secret, html, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == path && i.Title == title).Group);
    }

    [Fact]
    public async Task An_import_maps_the_keys_secrets_and_items()
    {
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'unsortedTabs' => 'bottom',", $"""
            'unsortedTabs' => 'bottom',
            	'rTorrentURL' => 'http://rtorrent.example.test',
            	'rTorrentURLOverride' => 'http://rtorrent.example.test/rutorrent/RPC2',
            	'rTorrentUsername' => 'fake-rtorrent-user',
            	'rTorrentPassword' => '{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-rtorrent-password")}',
            	'rTorrentSortOrder' => 'named',
            	'rTorrentIgnoreLabel' => 'tv',
            	'rTorrentLimit' => '50',
            	'homepagerTorrentEnabled' => true,
            	'homepagerTorrentAuth' => '3',
            	'uTorrentURL' => 'http://utorrent.example.test/gui',
            	'uTorrentPassword' => '{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-utorrent-password")}',
            	'uTorrentToken' => 'fake-cached-token',
            	'uTorrentHideSeeding' => 'true',
            	'homepageuTorrentEnabled' => 'true',
            	'homepageOrderuTorrent' => '2',
            	'jdownloaderURL' => 'http://myjd.example.test:8080',
            	'jdownloaderRefresh' => '30000',
            	'homepageJdownloaderEnabled' => false,
            """);
        await using var scope = _app.Factory.Services.CreateAsyncScope();

        await HomePort.Web.Import.ImportRunner.Create(scope.ServiceProvider)
            .ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, _app.Factory.DataPath, null, Cancel);

        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var rtorrent = await store.GetAsync<RTorrentSettings>(RTorrentSettings.Section, Cancel);
        Assert.Equal(("http://rtorrent.example.test", "http://rtorrent.example.test/rutorrent/RPC2", "fake-rtorrent-user", "named", "tv", 50),
            (rtorrent.Url, rtorrent.UrlOverride, rtorrent.Username, rtorrent.SortOrder, rtorrent.IgnoreLabel, rtorrent.Limit));
        var utorrent = await store.GetAsync<UTorrentSettings>(UTorrentSettings.Section, Cancel);
        Assert.Equal(("http://utorrent.example.test/gui", true), (utorrent.Url, utorrent.HideSeeding));
        Assert.Equal(30_000, (await store.GetAsync<JDownloaderSettings>(JDownloaderSettings.Section, Cancel)).RefreshMs);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal("fake-rtorrent-password", await secrets.GetAsync(RTorrentSettings.PasswordSecret, Cancel));
        Assert.Equal("fake-utorrent-password", await secrets.GetAsync(UTorrentSettings.PasswordSecret, Cancel));
        Assert.Equal("fake-cached-token", await secrets.GetAsync("unmapped.uTorrentToken", Cancel));
        var items = await scope.ServiceProvider.GetRequiredService<HomePortDb>().HomepageItems
            .Where(i => i.Type == "rtorrent" || i.Type == "utorrent" || i.Type == "jdownloader").OrderBy(i => i.Type).ToListAsync(Cancel);
        Assert.Equal([("jdownloader", false, 1, 18), ("rtorrent", true, 3, 15), ("utorrent", true, 1, 2)],
            items.Select(i => (i.Type, i.Enabled, i.RequiredGroupId, i.Order)));
    }

    [Fact]
    public async Task The_config_api_masks_the_passwords_and_moving_rtorrents_xml_rpc_address_needs_its_password()
    {
        await _app.SetUpAsync("rtorrent", new RTorrentSettings { Url = FakeRTorrent.BaseUrl }, RTorrentSettings.PasswordSecret, FakeRTorrent.Password);
        await _app.SetUpAsync("jdownloader", new JDownloaderSettings { Url = FakeJDownloader.BaseUrl }, JDownloaderSettings.PasswordSecret, FakeJDownloader.Password);
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;

        Assert.Equal(SecretStore.Masked, config.GetProperty("rTorrentPassword").GetString());
        Assert.Equal(SecretStore.Masked, config.GetProperty("jdownloaderPassword").GetString());
        Assert.Equal(string.Empty, config.GetProperty("uTorrentPassword").GetString());
        Assert.Equal(("datea", 200), (config.GetProperty("rTorrentSortOrder").GetString(), config.GetProperty("rTorrentLimit").GetInt32()));
        Assert.DoesNotContain(FakeRTorrent.Password, config.GetRawText(), StringComparison.Ordinal);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["rTorrentURLOverride"] = "http://evil.example.test/RPC2" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send rTorrentPassword again: with these changes it would go to another address or with a weaker certificate check.");
        // The same request URI written as an override keeps it; with the override in place, the URL no longer decides where it goes.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["rTorrentURLOverride"] = FakeRTorrent.BaseUrl + "/RPC2", ["rTorrentPassword"] = "***Secure***" }))
            .AssertSuccess("Config items updated");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["rTorrentURL"] = "http://anything.example.test" })).AssertSuccess("Config items updated");
        // The override is the request URI as typed: another path or query on the same host needs the password again.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["rTorrentURLOverride"] = FakeRTorrent.BaseUrl + "/?mode=other" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send rTorrentPassword again: with these changes it would go to another address or with a weaker certificate check.");
        Assert.Equal(FakeRTorrent.Password, await SecretAsync(RTorrentSettings.PasswordSecret));

        var mine = new JsonObject(JsonNode.Parse(config.GetRawText())!.AsObject()
            .Where(p => p.Key.StartsWith("jdownloader", StringComparison.Ordinal) || p.Key.StartsWith("uTorrent", StringComparison.Ordinal))
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        (await CompatCalls.PutAsync(admin, "/api/v2/config", mine)).AssertSuccess("Config items updated");
        Assert.Equal(FakeJDownloader.Password, await SecretAsync(JDownloaderSettings.PasswordSecret));
    }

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

    private Task<string?> SaveAsync(DownloaderApp app, CurrentUser caller, DownloaderSettings form, string? secret) =>
        InScopeAsync(async s => (await DownloaderAdmin.SaveAsync(s, app, caller, form, secret, Cancel))?.Message);

    private Task<DownloaderSettings> StoredAsync(DownloaderApp app) => InScopeAsync(s => app.ReadSettings(s.GetRequiredService<SettingsStore>(), Cancel));

    private Task<string?> SecretAsync(string name) => InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(name, Cancel));
}
