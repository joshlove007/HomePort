using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

public sealed class LaunchCompatTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public LaunchCompatTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<Tab> AddTabAsync(string name, int groupId, int order, string url = "https://app.example.test")
    {
        var tab = new Tab { Name = name, Url = url, Image = "dashboard-icons::plex", Enabled = true, GroupId = groupId, Order = order };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
        });
        return tab;
    }

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private static List<string> TabNames(JsonElement data) => [.. data.GetProperty("tabs").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];

    [Theory]
    [InlineData("TRUE", true)]
    [InlineData(" Yes ", true)]
    [InlineData("On", true)]
    [InlineData("1", true)]
    [InlineData("FALSE", false)]
    [InlineData("nope", false)]
    public void Launch_flags_read_boolean_strings_in_any_case(string stored, bool expected)
    {
        var config = new HomePort.Web.Settings.LaunchConfig(new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["ssoPlex"] = stored }, CurrentUser.Guest);

        Assert.Equal(expected, config.Flag("ssoPlex"));
    }

    [Fact]
    public async Task Config_and_launch_answers_are_never_cached()
    {
        using var admin = await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        using var guest = _factory.AnonymousClient();

        foreach (var (client, path) in new[] { (admin, "/api/v2/config"), (admin, "/api/v2/config/title"), (admin, "/api/v2/config/search/plex"), (guest, "/api/v2/launch"), (guest, "/api/v2/config") })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Cancel);
            Assert.True(response.Headers.CacheControl?.NoStore == true, $"{path}: {response.Headers.CacheControl}");
        }
    }

    [Fact]
    public async Task Ping_status_and_the_root_redirect()
    {
        using var client = _factory.AnonymousClient();
        await _factory.AddUserAsync(Unique("someone"), GroupLevels.User);

        var ping = await GetAsync(client, "/api/v2/ping");
        var status = await GetAsync(client, "/api/v2/status");
        using var root = await client.GetAsync(new Uri("/api/v2", UriKind.Relative), Cancel);
        using var rootSlash = await client.GetAsync(new Uri("/api/v2/", UriKind.Relative), Cancel);

        ping.AssertSuccess(null);
        Assert.Equal("pong", ping.Data.GetString());
        status.AssertSuccess(null);
        Assert.Equal("launch", status.Data.GetProperty("action").GetString());
        Assert.False(status.Data.TryGetProperty("php", out _));
        foreach (var response in new[] { root, rootSlash })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/api/v2/status", response.Headers.Location?.OriginalString);
        }
    }

    [Fact]
    public async Task Before_any_account_exists_status_asks_for_the_wizard()
    {
        using var factory = new HomePortFactory();
        using var client = factory.AnonymousClient();

        var status = await GetAsync(client, "/api/v2/status");
        var launch = await GetAsync(client, "/api/v2/launch");

        Assert.Equal("wizard", status.Data.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.False, launch.Data.GetProperty("tabs").ValueKind);
        Assert.Equal("wizard", launch.Data.GetProperty("status").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Launch_shows_each_caller_only_their_tabs_with_url_variables()
    {
        var prefix = Unique("L");
        var everyone = await AddTabAsync(prefix + "-everyone", GroupLevels.Guest, 1);
        var users = await AddTabAsync(prefix + "-users", GroupLevels.User, 2, "https://{domain}/u/{username_lower}?g={group_id}");
        var admins = await AddTabAsync(prefix + "-admins", GroupLevels.CoAdmin, 3);
        var username = Unique("Alice");
        using var alice = await _factory.SignedInClientAsync(await _factory.AddUserAsync(username, GroupLevels.User));
        using var guest = _factory.AnonymousClient();

        var asAlice = await GetAsync(alice, "/api/v2/launch");
        var asGuest = await GetAsync(guest, "/api/v2/launch");

        asAlice.AssertSuccess(null);
        // unsortedTabs "top" (the default) sends the highest order first.
        Assert.Equal([users.Name, everyone.Name], TabNames(asAlice.Data).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.Equal([everyone.Name], TabNames(asGuest.Data).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.DoesNotContain(admins.Name, TabNames(asAlice.Data));
        var aliceTab = asAlice.Data.GetProperty("tabs").EnumerateArray().Single(t => t.GetProperty("name").GetString() == users.Name);
        Assert.Equal($"https://localhost/u/{username.ToLowerInvariant()}?g=4", aliceTab.GetProperty("url").GetString());
        Assert.Equal(aliceTab.GetProperty("url").GetString(), aliceTab.GetProperty("access_url").GetString());

        Assert.Equal(4, asAlice.Data.GetProperty("user").GetProperty("groupID").GetInt32());
        Assert.Equal(username, asAlice.Data.GetProperty("user").GetProperty("username").GetString());
        Assert.Equal(GroupLevels.Guest, asGuest.Data.GetProperty("user").GetProperty("groupID").GetInt32());
        Assert.Equal(JsonValueKind.Array, asGuest.Data.GetProperty("categories").ValueKind);
        foreach (var member in new[] { "branch", "theme", "style", "version", "settings", "plugins", "appearance", "status", "sso", "warnings" })
        {
            Assert.True(asGuest.Data.TryGetProperty(member, out _), member);
        }

        Assert.False(asGuest.Data.GetProperty("status").TryGetProperty("userConfigPath", out _));
    }

    [Fact]
    public async Task Unsorted_tabs_at_the_bottom_come_lowest_order_first()
    {
        var prefix = Unique("B");
        var first = await AddTabAsync(prefix + "-1", GroupLevels.Guest, 10);
        var second = await AddTabAsync(prefix + "-2", GroupLevels.Guest, 20);
        using var admin = await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        using var guest = _factory.AnonymousClient();

        (await PutAsync(admin, "/api/v2/config", new { unsortedTabs = "bottom" })).AssertSuccess("Config items updated");
        var bottom = TabNames((await GetAsync(guest, "/api/v2/launch")).Data);
        (await PutAsync(admin, "/api/v2/config", new { unsortedTabs = "top" })).AssertSuccess("Config items updated");

        Assert.Equal([first.Name, second.Name], bottom.Where(n => n.StartsWith(prefix, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Only_admins_learn_when_client_secrets_expire()
    {
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync("oidc.entra", new OidcProviderSettings { Enabled = true, ClientId = "synthetic-client", ClientSecretExpires = "2030-05-01" }, Cancel);
            return true;
        });
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("co"), GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("user"), GroupLevels.User));

        var forCoAdmin = (await GetAsync(coAdmin, "/api/v2/launch")).Data.GetProperty("settings").GetProperty("misc").GetProperty("oidcSecretExpiry");
        var forUser = (await GetAsync(user, "/api/v2/launch")).Data.GetProperty("settings").GetProperty("misc").GetProperty("oidcSecretExpiry");

        Assert.Equal("2030-05-01", forCoAdmin.GetProperty("entra").GetProperty("expires").GetString());
        // PHP's empty array: [] rather than {}.
        Assert.Equal(JsonValueKind.Array, forUser.ValueKind);
        Assert.Equal(0, forUser.GetArrayLength());
    }

    [Fact]
    public async Task Launch_has_organizrs_shape_for_counts_urls_sso_apps_and_install_details()
    {
        var prefix = Unique("S");
        var tab = await AddTabAsync(prefix + "-tab", GroupLevels.User, 1, "https://{domain}/x");
        var hidden = await AddTabAsync(prefix + "-hidden", GroupLevels.Admin, 2);
        var categoryId = Random.Shared.Next(1000, 1_000_000);
        await _factory.UpdateAsync(async db =>
        {
            db.Categories.Add(new Category { CategoryId = categoryId, Name = prefix + "-cat", Order = 99 });
            await db.Tabs.Where(t => t.Id == tab.Id || t.Id == hidden.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CategoryId, categoryId), Cancel);
            await db.SaveChangesAsync(Cancel);
        });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("user"), GroupLevels.User));
        using var admin = await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));

        var asUser = (await GetAsync(user, "/api/v2/launch")).Data;
        var asAdmin = (await GetAsync(admin, "/api/v2/launch")).Data;

        var row = asUser.GetProperty("tabs").EnumerateArray().Single(t => t.GetProperty("name").GetString() == tab.Name);
        Assert.Equal("https://localhost/x", row.GetProperty("access_url").GetString());
        // count is the caller's visible tabs in the category.
        int Count(JsonElement launch) => launch.GetProperty("categories").EnumerateArray().Single(c => c.GetProperty("category_id").GetInt32() == categoryId).GetProperty("count").GetInt32();
        Assert.Equal(1, Count(asUser));
        Assert.Equal(2, Count(asAdmin));

        var settings = asUser.GetProperty("settings");
        var overseerr = settings.GetProperty("sso").GetProperty("overseerr");
        Assert.Equal(["enabled", "cookie", "url", "api"], overseerr.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.False, overseerr.GetProperty("url").ValueKind);
        Assert.Equal(JsonValueKind.False, settings.GetProperty("sso").GetProperty("jellyfin").GetProperty("url").ValueKind);
        Assert.True(settings.GetProperty("homepage").GetProperty("ombi").GetProperty("ombiDefaultFilterDenied").GetBoolean());
        Assert.False(settings.GetProperty("homepage").GetProperty("jackett").GetProperty("homepageJackettBackholeDownload").GetBoolean());
        Assert.Equal(JsonValueKind.False, settings.GetProperty("misc").GetProperty("return").ValueKind);
        Assert.Equal("", settings.GetProperty("misc").GetProperty("installType").GetString());
        Assert.Equal("", settings.GetProperty("misc").GetProperty("installedPlugins").GetString());
        Assert.NotEqual("", asAdmin.GetProperty("settings").GetProperty("misc").GetProperty("installType").GetString());
    }

    [Fact]
    public async Task Sso_values_echo_the_callers_own_cookies_and_no_secret_is_sent()
    {
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync("homepage.plex.token", "synthetic-plex-token-9", Cancel);
            await s.GetRequiredService<SecretStore>().SetAsync(CompatKeys.HashSecret, "synthetic-install-hash-9", Cancel);
            return true;
        });
        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/launch", UriKind.Relative));
        request.Headers.Add("Cookie", "mpt=synthetic-mpt; user-abc-def=%7B%7D");

        using var response = await client.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var data = JsonElement.Parse(text).GetProperty("response").GetProperty("data");
        var sso = data.GetProperty("sso");

        Assert.Equal("synthetic-mpt", sso.GetProperty("myPlexAccessToken").GetString());
        Assert.Equal(JsonValueKind.False, sso.GetProperty("jellyfin_credentials").ValueKind);
        Assert.Equal(JsonValueKind.False, sso.GetProperty("id_token").ValueKind);
        Assert.Equal(JsonValueKind.False, sso.GetProperty("komga_token").ValueKind);
        Assert.True(sso.TryGetProperty("user-abc-def", out _));
        Assert.True(data.GetProperty("settings").GetProperty("sso").GetProperty("plex").GetProperty("token").GetBoolean());
        Assert.DoesNotContain("synthetic-plex-token", text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-install-hash", text, StringComparison.Ordinal);
        Assert.DoesNotContain("***Secure***", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sso_app_urls_and_token_flags_only_go_to_callers_the_sso_is_on_for()
    {
        using var factory = new HomePortFactory();
        using var admin = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        using var guest = factory.AnonymousClient();
        (await PutAsync(admin, "/api/v2/config", new
        {
            overseerrURL = "http://seerr.internal.test:5055",
            overseerrToken = "synthetic-seerr-key",
            tautulliURL = "http://tautulli.internal.test",
            ssoTautulliAuth = "1",
            jellyfinURL = "http://jellyfin.internal.test",
        })).AssertSuccess("Config items updated");

        using var offResponse = await guest.GetAsync(new Uri("/api/v2/launch", UriKind.Relative), Cancel);
        var off = await offResponse.Content.ReadAsStringAsync(Cancel);
        (await PutAsync(admin, "/api/v2/config", new { ssoOverseerr = true, ssoTautulli = true })).AssertSuccess("Config items updated");
        var on = (await GetAsync(guest, "/api/v2/launch")).Data.GetProperty("settings").GetProperty("sso");

        Assert.DoesNotContain("internal.test", off, StringComparison.Ordinal);
        var offSso = JsonElement.Parse(off).GetProperty("response").GetProperty("data").GetProperty("settings").GetProperty("sso");
        Assert.Equal(JsonValueKind.False, offSso.GetProperty("overseerr").GetProperty("api").ValueKind);
        Assert.Equal("http://seerr.internal.test:5055", on.GetProperty("overseerr").GetProperty("url").GetString());
        Assert.True(on.GetProperty("overseerr").GetProperty("api").GetBoolean());
        // Tautulli SSO is for Co-Admins and up here, so a guest still doesn't learn its address.
        Assert.Equal(JsonValueKind.False, on.GetProperty("tautulli").GetProperty("url").ValueKind);
        Assert.Equal(JsonValueKind.False, on.GetProperty("jellyfin").GetProperty("url").ValueKind);
    }

    [Fact]
    public async Task Access_url_falls_back_to_the_local_url_when_a_tab_has_only_that()
    {
        // Its own user: without any, /launch reports an install not set up yet (no tabs), whichever tests ran before.
        await _factory.AddUserAsync(Unique("someone"), GroupLevels.User);
        var tab = await AddTabAsync(Unique("local"), GroupLevels.Guest, 1, url: "");
        await _factory.UpdateAsync(db => db.Tabs.Where(t => t.Id == tab.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.LocalUrl, "http://{domain}/local"), Cancel));
        using var guest = _factory.AnonymousClient();

        var row = (await GetAsync(guest, "/api/v2/launch")).Data.GetProperty("tabs").EnumerateArray().Single(t => t.GetProperty("name").GetString() == tab.Name);

        Assert.Equal("http://localhost/local", row.GetProperty("access_url").GetString());
    }

    [Fact]
    public async Task The_api_key_launches_as_admin()
    {
        var prefix = Unique("K");
        var adminTab = await AddTabAsync(prefix + "-admin", GroupLevels.Admin, 1);
        await _factory.AddUserAsync(Unique("someone"), GroupLevels.User);
        var key = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        using var client = _factory.AnonymousClient();

        var data = (await GetAsync(client, "/api/v2/launch?apikey=" + key)).Data;

        Assert.Contains(adminTab.Name, TabNames(data));
        Assert.Equal(0, data.GetProperty("user").GetProperty("groupID").GetInt32());
    }
}
