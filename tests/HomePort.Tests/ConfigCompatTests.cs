using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Compat;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

public sealed class ConfigCompatTests : IClassFixture<HomePortFactory>
{
    private const string Masked = "***Secure***";

    private readonly HomePortFactory _factory;

    public ConfigCompatTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<HttpClient> SignedInAsync(int groupId) => await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(Unique("cfg"), groupId));

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task<string?> SecretAsync(string name) => WithScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(name, Cancel));

    private async Task SetSecretAsync(string name, string value)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Cancel);
    }

    private Task<string?> SectionAsync(string name) => _factory.QueryAsync(db => db.Settings.Where(s => s.Name == name).Select(s => s.Json).FirstOrDefaultAsync(Cancel));

    private static Task<CompatResult> PutWithKeyAsync(HttpClient client, string apiKey, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Token", apiKey);
        return SendAsync(client, request);
    }

    [Theory]
    [InlineData("GET", "/api/v2/config")]
    [InlineData("GET", "/api/v2/config/title")]
    [InlineData("GET", "/api/v2/config/search/title")]
    [InlineData("PUT", "/api/v2/config")]
    public async Task Every_config_route_needs_level_1(string method, string path)
    {
        using var user = await SignedInAsync(GroupLevels.PowerUser);
        using var guest = _factory.AnonymousClient();

        foreach (var client in new[] { user, guest })
        {
            var result = await SendAsync(client, new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(new { title = "x" }) });
            result.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }
    }

    [Fact]
    public async Task Get_masks_every_stored_secret_and_never_sends_its_value()
    {
        using var client = await SignedInAsync(GroupLevels.CoAdmin);
        await SetSecretAsync("homepage.plex.token", "synthetic-plex-token-1");
        await SetSecretAsync(SettingsMap.UnmappedSecretName("examplePluginToken"), "synthetic-example-plugin-token-1");
        await SetSecretAsync(CompatKeys.HashSecret, "synthetic-install-hash-1");
        await _factory.UpdateAsync(db => db.Secrets.Where(s => s.Name == "homepage.unifi.password").ExecuteDeleteAsync(Cancel));

        using var response = await client.GetAsync(new Uri("/api/v2/config", UriKind.Relative), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var data = JsonElement.Parse(text).GetProperty("response").GetProperty("data");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Masked, data.GetProperty("plexToken").GetString());
        Assert.Equal(Masked, data.GetProperty("examplePluginToken").GetString());
        Assert.Equal(Masked, data.GetProperty("organizrHash").GetString());
        Assert.Equal(string.Empty, data.GetProperty("unifiPassword").GetString());
        Assert.DoesNotContain("synthetic-", text, StringComparison.Ordinal);
        // Defaults are merged in for keys nothing saved.
        Assert.Equal("top", data.GetProperty("unsortedTabs").GetString());
        Assert.Equal("v2-master", data.GetProperty("branch").GetString());
    }

    [Fact]
    public async Task Get_one_and_search_follow_the_contract()
    {
        using var client = await SignedInAsync(GroupLevels.CoAdmin);
        await SetSecretAsync(CompatKeys.HashSecret, "synthetic-install-hash-2");

        var hash = await GetAsync(client, "/api/v2/config/organizrHash");
        var missing = await GetAsync(client, "/api/v2/config/noSuchKey");
        var search = await GetAsync(client, "/api/v2/config/search/QBITTORRENTPASS");
        var nothing = await GetAsync(client, "/api/v2/config/search/zzzNothingMatches");

        hash.AssertSuccess("The value for organizrHash");
        Assert.Equal(Masked, hash.Data.GetString());
        missing.AssertError(HttpStatusCode.NotFound, "noSuchKey is not defined or is blank");
        search.AssertSuccess("Search results for term: QBITTORRENTPASS");
        Assert.Equal(["qBittorrentPassword"], search.Data.EnumerateObject().Select(p => p.Name));
        Assert.Empty(nothing.Data.EnumerateObject());
    }

    [Fact]
    public async Task Put_writes_the_importers_sections_and_get_reads_them_back()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);

        var result = await PutAsync(client, "/api/v2/config", new
        {
            rememberMeDays = "14",
            matchUserIP = "true",
            oidcEntraScopes = "openid, email",
            oidcGroupMappings = """{"family":"4","admins":0}""",
            plexURL = "https://plex.example.test",
            // A Plex token another test stored only goes to a new URL when it's sent again.
            plexToken = "synthetic-plex-token-put",
            homepagePlexEnabled = true,
            homepagePlexAuth = "4",
            homepageOrderplexrecent = 3,
            formKey = "ignored",
        });

        result.AssertSuccess("Config items updated");
        using var signin = JsonDocument.Parse((await SectionAsync("signin"))!);
        Assert.Equal(14, signin.RootElement.GetProperty("rememberMeDays").GetInt32());
        Assert.True(signin.RootElement.GetProperty("matchUserIp").GetBoolean());
        var entra = await WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>("oidc.entra", Cancel));
        Assert.Equal(["openid", "email"], entra.Scopes);
        var oidc = await WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>("oidc", Cancel));
        Assert.Equal(new Dictionary<string, int> { ["family"] = 4, ["admins"] = 0 }, oidc.GroupMappings);
        var plex = await _factory.QueryAsync(db => db.HomepageItems.SingleAsync(i => i.Type == "plex", Cancel));
        Assert.Equal((true, 4, 3), (plex.Enabled, plex.RequiredGroupId, plex.Order));
        Assert.DoesNotContain("formKey", await SectionAsync(SettingsMap.UnmappedSection) ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var config = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.Equal(14, config.GetProperty("rememberMeDays").GetInt32());
        Assert.True(config.GetProperty("matchUserIP").GetBoolean());
        Assert.Equal("openid,email", config.GetProperty("oidcEntraScopes").GetString());
        Assert.Equal("https://plex.example.test", config.GetProperty("plexURL").GetString());
        Assert.True(config.GetProperty("homepagePlexEnabled").GetBoolean());
        Assert.Equal(4, config.GetProperty("homepagePlexAuth").GetInt32());
        Assert.Equal(3, config.GetProperty("homepageOrderplexnowplaying").GetInt32());
        var audit = Assert.Single(await _factory.AuditAsync("config.update"), a => a.Detail!.Contains("rememberMeDays", StringComparison.Ordinal));
        Assert.Contains("plexURL", audit.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("plex.example.test", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_nas_rotation_script_can_replace_the_entra_secret_with_the_api_key()
    {
        using var client = _factory.AnonymousClient();
        var apiKey = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        await SetSecretAsync("oidc.entra.clientSecret", "synthetic-old-secret");

        var result = await PutWithKeyAsync(client, apiKey, new { oidcEntraClientSecret = "synthetic-new-secret", oidcEntraClientSecretExpires = "2027-01-31" });

        result.AssertSuccess("Config items updated");
        Assert.Equal("synthetic-new-secret", await SecretAsync(OidcProviderSettings.SecretName("entra")));
        var entra = await WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>("oidc.entra", Cancel));
        Assert.Equal(new DateOnly(2027, 1, 31), entra.ClientSecretExpiryDate);
        var read = await GetAsync(client, "/api/v2/config/oidcEntraClientSecret?apikey=" + apiKey);
        Assert.Equal(Masked, read.Data.GetString());
        var audit = await _factory.AuditAsync("config.update");
        Assert.Contains(audit, a => a.Username == "Organizr API" && a.Detail!.Contains("oidcEntraClientSecret", StringComparison.Ordinal));
        Assert.DoesNotContain(audit, a => a.Detail!.Contains("synthetic", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Masked_keeps_a_secret_and_empty_clears_it()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);
        await SetSecretAsync("homepage.qbittorrent.password", "synthetic-qbit");

        (await PutAsync(client, "/api/v2/config", new { qBittorrentPassword = Masked, qBittorrentUsername = "seed" })).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-qbit", await SecretAsync("homepage.qbittorrent.password"));

        (await PutAsync(client, "/api/v2/config", new { qBittorrentPassword = "" })).AssertSuccess("Config items updated");
        Assert.Null(await SecretAsync("homepage.qbittorrent.password"));

        // Password-type keys are stored as given, not encrypted Organizr-style.
        (await PutAsync(client, "/api/v2/config", new { qBittorrentPassword = "synthetic-plain" })).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-plain", await SecretAsync("homepage.qbittorrent.password"));
    }

    /// <summary>Half a character in a name or a text is refused, sent or stored, and nothing stored next to it is lost.</summary>
    [Theory]
    [InlineData("""{"\ud800":"1"}""")]
    [InlineData("""{"rememberMe":true,"nested":{"\ud800":1}}""")]
    [InlineData("""{"rememberMe":true,"nested":["\udc00"]}""")]
    public async Task Half_a_character_is_refused(string broken)
    {
        // Its own HomePort: what can't be read would stay so for the other tests.
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        using var content = new StringContent(broken, System.Text.Encoding.UTF8, "application/json");
        var sent = await CompatCalls.SendAsync(client, new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative)) { Content = content });
        sent.AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableMessage);

        await factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == SettingsMap.UnmappedSection).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
            db.Settings.Add(new SettingsSection { Name = SettingsMap.UnmappedSection, Json = broken, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v2/config")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(client, "/api/v2/config", new { examplePluginURL = "https://plugin.example.test" })).Status);
        Assert.Equal(broken, await factory.QueryAsync(db => db.Settings.Where(s => s.Name == SettingsMap.UnmappedSection).Select(s => s.Json).SingleAsync(Cancel)));
    }

    /// <summary>The app sign-ons only follow a sign-in, so an Admin may repair each of them by its key, and the audit log says so.</summary>
    [Theory]
    [InlineData("sso.jellyfin", "ssoJellyfin")]
    [InlineData("sso.plex", "ssoPlex")]
    [InlineData("sso.seerr", "ssoOverseerr")]
    public async Task An_app_sign_on_that_cant_be_read_is_repaired_by_its_key(string section, string key)
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = section, Json = """{"enabled":null}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        (await PutAsync(client, "/api/v2/config", new Dictionary<string, object> { [key] = true })).AssertSuccess("Config items updated");

        var (json, repairs) = await factory.QueryAsync(async db => (
            await db.Settings.Where(s => s.Name == section).Select(s => s.Json).SingleAsync(Cancel),
            await db.AuditLog.CountAsync(a => a.Action == "settings.repair", Cancel)));
        Assert.True(JsonElement.Parse(json).GetProperty("enabled").GetBoolean());
        Assert.Equal(1, repairs);
    }

    [Fact]
    public void Every_app_sign_on_follows_the_same_rule()
    {
        var apps = HomePort.Web.Backups.SettingsCheck.KnownSections.Where(s => s.Any(type => type.Namespace!.StartsWith("HomePort.Web.Sso.", StringComparison.Ordinal))).Select(s => s.Key).ToList();
        Assert.Equal(["sso.jellyfin", "sso.plex", "sso.seerr"], apps.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(apps, HomePort.Web.Backups.SettingsCheck.NeedsItsPage);
    }

    /// <summary>The keys that end up in the unmapped section and the directory's, whatever is stored there already.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("{}", """{"mode":"internal","hosts":[],"enabled":false,"directoryType":"activeDirectory"}""")]
    [InlineData("""{"PHPMAILER-emailTemplateReset":"","installedPlugins":{"0":"x"},"authBackend":"plex"}""", """{"enabled":false,"mode":"","hosts":[],"userPrefix":null,"verifyCertificate":true}""")]
    public async Task A_fresh_install_and_rows_of_an_older_version_can_be_saved(string? unmapped, string? ldap)
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            foreach (var (name, json) in new[] { (SettingsMap.UnmappedSection, unmapped), (LdapSettings.Section, ldap) })
            {
                await db.Settings.Where(s => s.Name == name).ExecuteDeleteAsync(Cancel);
                if (json is not null)
                {
                    db.Settings.Add(new SettingsSection { Name = name, Json = json, Updated = DateTime.UtcNow.AddYears(-1) });
                }
            }

            db.Secrets.Add(new Secret { Name = SettingsMap.UnmappedSecretName("plugin.apiKey"), ProtectedValue = "synthetic", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        (await PutAsync(client, "/api/v2/config", new { authBackend = "ldap", authType = "both", ldapType = "2", authBackendHost = "ldaps://dc.example.test" })).AssertSuccess("Config items updated");
        (await PutAsync(client, "/api/v2/config", new { examplePluginURL = "https://plugin.example.test", examplePluginToken = "synthetic-token" })).AssertSuccess("Config items updated");
        (await PutAsync(client, "/api/v2/config", new { authBackend = "plex" })).AssertSuccess("Config items updated");
        Assert.Equal("https://plugin.example.test", (await GetAsync(client, "/api/v2/config/examplePluginURL")).Data.GetString());
    }

    /// <summary>A key may have a dot in it. Its secret still belongs to the unmapped section, which can't be read here.</summary>
    [Fact]
    public async Task An_unknown_secret_with_a_dot_in_its_name_belongs_to_the_unmapped_section()
    {
        Assert.Equal(SettingsMap.UnmappedSection, SettingsMap.SectionOfSecret(SettingsMap.UnmappedSecretName("plugin.apiKey")));
        Assert.Equal("homepage.plex", SettingsMap.SectionOfSecret("homepage.plex.token"));

        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = SettingsMap.UnmappedSection, Json = "{", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        var body = new Dictionary<string, string> { ["plugin.apiKey"] = "synthetic" };
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(client, "/api/v2/config", body)).Status);
        Assert.False(await factory.QueryAsync(db => db.Secrets.AnyAsync(s => s.Name == SettingsMap.UnmappedSecretName("plugin.apiKey"), Cancel)));
    }

    [Fact]
    public async Task Unknown_keys_go_to_the_unmapped_bag_and_secret_looking_ones_to_the_secret_store()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);

        var result = await PutAsync(client, "/api/v2/config", new
        {
            examplePluginURL = "https://plugin.example.test",
            homepageExamplePluginEnabled = "true",
            examplePluginNote = (string?)null,
            dbLocation = @"data\db",
            otherPluginToken = "synthetic-other-plugin",
            nested = new { inner = 1 },
        });

        result.AssertSuccess("Config items updated");
        using var bag = JsonDocument.Parse((await SectionAsync(SettingsMap.UnmappedSection))!);
        Assert.Equal("https://plugin.example.test", bag.RootElement.GetProperty("examplePluginURL").GetString());
        Assert.True(bag.RootElement.GetProperty("homepageExamplePluginEnabled").GetBoolean());
        Assert.Equal(string.Empty, bag.RootElement.GetProperty("examplePluginNote").GetString());
        Assert.Equal("/data/db/", bag.RootElement.GetProperty("dbLocation").GetString());
        Assert.Equal(1, bag.RootElement.GetProperty("nested").GetProperty("inner").GetInt32());
        Assert.False(bag.RootElement.TryGetProperty("otherPluginToken", out _));
        Assert.Equal("synthetic-other-plugin", await SecretAsync(SettingsMap.UnmappedSecretName("otherPluginToken")));

        var config = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.Equal("https://plugin.example.test", config.GetProperty("examplePluginURL").GetString());
        Assert.Equal(Masked, config.GetProperty("otherPluginToken").GetString());
    }

    [Fact]
    public async Task Directory_keys_map_to_the_ldap_section()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);

        (await PutAsync(client, "/api/v2/config", new { authBackend = "ldap", authType = "both", ldapType = "2", authBackendHost = "ldaps://dc.example.test" }))
            .AssertSuccess("Config items updated");

        var ldap = await WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, Cancel));
        Assert.Equal((true, "both", "openLdap"), (ldap.Enabled, ldap.Mode, ldap.DirectoryType));
        Assert.Equal(["ldaps://dc.example.test"], ldap.Hosts);
        var config = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.Equal(("ldap", "2"), (config.GetProperty("authBackend").GetString(), config.GetProperty("ldapType").GetString()));

        (await PutAsync(client, "/api/v2/config", new { authBackend = "plex" })).AssertSuccess("Config items updated");
        Assert.False((await WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, Cancel))).Enabled);
        Assert.Equal("plex", (await GetAsync(client, "/api/v2/config/authBackend")).Data.GetString());
        (await PutAsync(client, "/api/v2/config", new { ldapType = "9" })).AssertError(HttpStatusCode.UnprocessableEntity, "ldapType is invalid");
    }

    [Fact]
    public async Task Bad_requests_are_refused_without_writing_anything()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);
        var before = await SectionAsync("signin");

        (await PutAsync(client, "/api/v2/config", new { })).AssertError(HttpStatusCode.Conflict, "No data submitted");
        (await PutAsync(client, "/api/v2/config", new { FORMKEY = "x" })).AssertError(HttpStatusCode.Conflict, "No data submitted");
        (await PutAsync(client, "/api/v2/config", new { rememberMe = true, loginAttempts = "lots" })).AssertError(HttpStatusCode.UnprocessableEntity, "loginAttempts is invalid");
        (await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = """{"x":"admin"}""" })).AssertError(HttpStatusCode.UnprocessableEntity, "oidcGroupMappings is invalid");
        (await PutAsync(client, "/api/v2/config", new { oidcEntraClientSecretExpires = "soon" })).AssertError(HttpStatusCode.UnprocessableEntity, "oidcEntraClientSecretExpires is invalid");
        (await PutAsync(client, "/api/v2/config", new { organizrHash = "synthetic-new-hash" })).AssertError(HttpStatusCode.UnprocessableEntity, "organizrHash can't be changed");
        (await PutAsync(client, "/api/v2/config", new { uuid = "00000000-0000-0000-0000-000000000000" })).AssertError(HttpStatusCode.UnprocessableEntity, "uuid can't be changed");
        (await PutAsync(client, "/api/v2/config", new { organizrAPI = "short" })).AssertError(HttpStatusCode.UnprocessableEntity, "organizrAPI is invalid");

        Assert.Equal(before, await SectionAsync("signin"));
    }

    [Fact]
    public async Task Co_admins_change_appearance_but_not_trust_settings_or_secrets()
    {
        using var client = await SignedInAsync(GroupLevels.CoAdmin);
        var title = Unique("Portal");

        (await PutAsync(client, "/api/v2/config", new { title, loginResetText = "Forgot?", homepageBookmarksEnabled = true }))
            .AssertSuccess("Config items updated");
        Assert.Equal(title, (await GetAsync(client, "/api/v2/config/title")).Data.GetString());

        foreach (var forbidden in new object[] { new { title = "x", authType = "both" }, new { plexToken = "synthetic" }, new { plexURL = "https://evil.example.test" }, new { loginForgotUsernameUrl = "https://ship.example.test/forgot-username" }, new { someUnknownKey = "x" } })
        {
            (await PutAsync(client, "/api/v2/config", forbidden)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        Assert.Equal(title, (await GetAsync(client, "/api/v2/config/title")).Data.GetString());
    }

    [Theory]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    public async Task A_cross_site_browser_put_is_refused(string header, string value)
    {
        using var client = await SignedInAsync(GroupLevels.Admin);
        var title = Unique("Csrf");
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative)) { Content = JsonContent.Create(new { title }) };
        request.Headers.Add(header, value);

        (await SendAsync(client, request)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/config");

        var stored = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.False(stored.TryGetProperty("title", out var current) && current.GetString() == title);
        var sameOrigin = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative)) { Content = JsonContent.Create(new { title }) };
        sameOrigin.Headers.Add("Origin", "http://localhost");
        (await SendAsync(client, sameOrigin)).AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task Unknown_keys_with_secrets_inside_go_to_the_secret_store_whole()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            var bag = await db.Settings.FindAsync([SettingsMap.UnmappedSection], Cancel);
            var json = ConfigView.Parse(bag?.Json ?? "{}");
            json["sonarrServers"] = JsonNode.Parse("""{"main":{"url":"https://sonarr.example.test","apiKey":"synthetic-nested-1"}}""");
            json["legacyList"] = JsonNode.Parse("""[{"name":"a","password":"synthetic-nested-2"}]""");
            if (bag is null)
            {
                db.Settings.Add(new SettingsSection { Name = SettingsMap.UnmappedSection, Json = json.ToJsonString() });
            }
            else
            {
                bag.Json = json.ToJsonString();
            }

            await db.SaveChangesAsync(Cancel);
        });

        // Already in the bag (an older save): masked on the way out.
        using var response = await client.GetAsync(new Uri("/api/v2/config", UriKind.Relative), Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        Assert.DoesNotContain("synthetic-nested", text, StringComparison.Ordinal);
        var data = JsonElement.Parse(text).GetProperty("response").GetProperty("data");
        Assert.Equal(Masked, data.GetProperty("sonarrServers").GetString());
        Assert.Equal(Masked, data.GetProperty("legacyList").GetString());

        // Written now: the whole value is one secret, and the key leaves the bag.
        var value = new { main = new { url = "https://sonarr.example.test", apiKey = "synthetic-nested-3" } };
        (await PutAsync(client, "/api/v2/config", new { sonarrServers = value })).AssertSuccess("Config items updated");

        Assert.Equal(JsonSerializer.Serialize(value), await SecretAsync(SettingsMap.UnmappedSecretName("sonarrServers")));
        Assert.DoesNotContain("sonarrServers", await SectionAsync(SettingsMap.UnmappedSection) ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(Masked, (await GetAsync(client, "/api/v2/config/sonarrServers")).Data.GetString());
    }

    [Fact]
    public async Task An_unknown_key_kept_as_a_secret_stays_one()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);
        var name = SettingsMap.UnmappedSecretName("legacyThing");
        await SetSecretAsync(name, "synthetic-legacy");

        (await PutAsync(client, "/api/v2/config", new { legacyThing = Masked })).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-legacy", await SecretAsync(name));
        Assert.DoesNotContain("legacyThing", await SectionAsync(SettingsMap.UnmappedSection) ?? string.Empty, StringComparison.Ordinal);

        (await PutAsync(client, "/api/v2/config", new { legacyThing = "synthetic-replaced" })).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-replaced", await SecretAsync(name));
        Assert.DoesNotContain("legacyThing", await SectionAsync(SettingsMap.UnmappedSection) ?? string.Empty, StringComparison.Ordinal);

        (await PutAsync(client, "/api/v2/config", new { legacyThing = "" })).AssertSuccess("Config items updated");
        Assert.Null(await SecretAsync(name));
        Assert.DoesNotContain("legacyThing", await SectionAsync(SettingsMap.UnmappedSection) ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_config_read_and_saved_back_changes_nothing_on_a_fresh_install_or_a_configured_one()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));

        await AssertSaveBackChangesNothingAsync(factory, client);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
            await secrets.SetAsync("homepage.plex.token", "synthetic-roundtrip-plex", Cancel);
            await secrets.SetAsync(SettingsMap.UnmappedSecretName("oldThing"), "synthetic-roundtrip-old", Cancel);
            await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
            // Saved by HomePort's own pages: typed classes write every property, nulls included.
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(SigninSettings.Section, new SigninSettings { Title = "Welcome", RememberMeDays = 14 }, Cancel);
        }

        (await PutAsync(client, "/api/v2/config", new
        {
            authBackend = "ldap",
            authType = "both",
            authBackendHost = "ldaps://dc1.example.test, ldaps://dc2.example.test",
            ldapType = "2",
            oidcGroupMappings = """{"family":4,"admins":"0"}""",
            oidcEntraScopes = "openid,email",
            homepagePlexEnabled = true,
            homepageOrderplexrecent = 5,
            sonarrURL = "https://sonarr.example.test",
            sabnzbdToken = "synthetic-roundtrip-sab",
            nested = JsonNode.Parse("""{"list":[1,2]}"""),
            title = "Round trip",
        })).AssertSuccess("Config items updated");

        await AssertSaveBackChangesNothingAsync(factory, client);
    }

    /// <summary>GET then PUT of the very same body leaves every settings row, secret and widget row byte for byte as it was.</summary>
    private static async Task AssertSaveBackChangesNothingAsync(HomePortFactory factory, HttpClient client)
    {
        Task<List<string>> SnapshotAsync() => factory.QueryAsync(async db =>
        {
            var settings = await db.Settings.AsNoTracking().OrderBy(s => s.Name).Select(s => s.Name + "=" + s.Json).ToListAsync(Cancel);
            var secrets = await db.Secrets.AsNoTracking().OrderBy(s => s.Name).Select(s => s.Name + "=" + s.ProtectedValue).ToListAsync(Cancel);
            var widgets = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Id).Select(i => $"{i.Type}={i.Enabled},{i.RequiredGroupId},{i.Order}").ToListAsync(Cancel);
            return (List<string>)[.. settings, .. secrets, .. widgets];
        });
        var audits = (await factory.AuditAsync("config.update")).Count;
        var before = await SnapshotAsync();
        var config = (await GetAsync(client, "/api/v2/config")).Data.GetRawText();

        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative))
        {
            Content = new StringContent(config, System.Text.Encoding.UTF8, "application/json"),
        };
        (await SendAsync(client, request)).AssertSuccess("Config items updated");

        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(config, (await GetAsync(client, "/api/v2/config")).Data.GetRawText());
        Assert.Equal(audits, (await factory.AuditAsync("config.update")).Count);
    }

    [Fact]
    public async Task Unsaved_settings_read_as_what_homeport_runs_with()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));

        var config = (await GetAsync(client, "/api/v2/config")).Data;

        // Typed settings classes win over Organizr's defaults where they differ.
        Assert.Equal(new SigninSettings().Layout, config.GetProperty("oidcLoginLayout").GetString());
        Assert.Equal(string.Empty, config.GetProperty("oidcEntraName").GetString());
        Assert.Equal(string.Empty, config.GetProperty("oidcEntraScopes").GetString());
        // Sections without a typed class yet keep Organizr's default.
        Assert.True(config.GetProperty("unifiDisableCertCheck").GetBoolean());
    }
    [Fact]
    public async Task Whole_numbers_stay_whole_numbers_so_flags_sent_as_1_read_true()
    {
        using var client = await SignedInAsync(GroupLevels.Admin);

        (await PutAsync(client, "/api/v2/config", new { ssoOmbi = 1 })).AssertSuccess("Config items updated");
        var launch = (await GetAsync(client, "/api/v2/launch")).Data;

        Assert.IsType<long>(SettingsMap.Scalar(JsonNode.Parse("1")));
        Assert.IsType<double>(SettingsMap.Scalar(JsonNode.Parse("1.5")));
        Assert.True(launch.GetProperty("settings").GetProperty("sso").GetProperty("ombi").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Imported_raw_values_saved_back_unchanged_write_nothing()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            // As the importer keeps them: verbatim, not normalised the way a PUT would.
            db.Settings.Add(new SettingsSection
            {
                Name = SettingsMap.UnmappedSection,
                Json = """{"dbLocation":"data\\db","ssoOmbi":"true","nothing":null,"homepageOrderSonarr":"7"}""",
            });
            await db.SaveChangesAsync(Cancel);
        });

        await AssertSaveBackChangesNothingAsync(factory, client);
    }

    [Fact]
    public async Task A_secret_that_is_sent_is_saved_and_audited_whatever_is_stored()
    {
        using var client = _factory.AnonymousClient();
        var apiKey = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        var rotation = new { oidcSynologyClientSecret = "synthetic-same-secret", oidcEntraClientSecretExpires = "2028-02-29" };
        (await PutWithKeyAsync(client, apiKey, rotation)).AssertSuccess("Config items updated");
        var row = await _factory.QueryAsync(db => db.Secrets.AsNoTracking().SingleAsync(s => s.Name == "oidc.synology.clientSecret", Cancel));
        var audits = (await _factory.AuditAsync("config.update")).Count;

        (await PutWithKeyAsync(client, apiKey, rotation)).AssertSuccess("Config items updated");

        var again = await _factory.QueryAsync(db => db.Secrets.AsNoTracking().SingleAsync(s => s.Name == "oidc.synology.clientSecret", Cancel));
        Assert.NotEqual(row.ProtectedValue, again.ProtectedValue);
        var entries = await _factory.AuditAsync("config.update");
        Assert.Equal(audits + 1, entries.Count);
        Assert.Contains(entries, entry => entry.Detail == "Config keys: oidcSynologyClientSecret");
    }

    [Fact]
    public async Task A_default_group_left_unset_stays_distinct_from_an_explicit_group()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        async Task<int?> StoredAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Cancel)).DefaultGroupId;
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(OidcSettings.Section, new OidcSettings { DefaultGroupId = null }, Cancel);
        }

        // null ("the group flagged default") reads empty, and survives a save-back.
        Assert.Equal(string.Empty, (await GetAsync(client, "/api/v2/config/oidcDefaultGroupId")).Data.GetString());
        await AssertSaveBackChangesNothingAsync(factory, client);
        Assert.Null(await StoredAsync());

        // An explicit 4 is stored as 4, though 4 is also the class's default.
        (await PutAsync(client, "/api/v2/config", new { oidcDefaultGroupId = "4" })).AssertSuccess("Config items updated");
        Assert.Equal(GroupLevels.User, await StoredAsync());
        Assert.Equal(4, (await GetAsync(client, "/api/v2/config/oidcDefaultGroupId")).Data.GetInt32());

        (await PutAsync(client, "/api/v2/config", new { oidcDefaultGroupId = "" })).AssertSuccess("Config items updated");
        Assert.Null(await StoredAsync());
        Assert.Equal(string.Empty, (await GetAsync(client, "/api/v2/config/oidcDefaultGroupId")).Data.GetString());
    }

    [Fact]
    public async Task Imported_group_mappings_with_string_ids_saved_back_write_nothing()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "oidc", Json = """{"enabled":false,"groupMappings":{"family":"4","admins":"0"}}""" });
            db.Settings.Add(new SettingsSection { Name = "oidc.entra", Json = """{"groupMappings":{"staff":"2"},"scopes":["openid"]}""" });
            await db.SaveChangesAsync(Cancel);
        });

        Assert.Equal("""{"family":"4","admins":"0"}""", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString());
        await AssertSaveBackChangesNothingAsync(factory, client);

        // A real change is still written, with numeric ids.
        (await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = """{"family":"3"}""" })).AssertSuccess("Config items updated");
        Assert.Equal("""{"family":3}""", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString());
    }

    [Fact]
    public async Task Single_sign_on_keys_say_who_gets_admin_rights_first_and_keep_what_waits_waiting()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "oidc", Json = """{"enabled":true,"updateGroupsOnLogin":true,"groupMappings":{"family":3}}""" });
            db.Settings.Add(new SettingsSection { Name = "oidc.entra", Json = """{"enabled":true,"tenantId":"00000000-0000-0000-0000-000000000001","clientId":"synthetic","heldGroups":["Crew"]}""" });
            await db.SaveChangesAsync(Cancel);
        });

        // Another way to write what waits: nobody gets anything by it, so nothing is asked.
        (await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = """{"family":3,"/Crew":0}""" })).AssertSuccess("Config items updated");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var provider = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>("oidc.entra", Cancel);
            Assert.Equal(["Crew", "/Crew"], provider.HeldGroups);
        }

        var mappings = """{"family":3,"/Crew":0,"Bosses":0}""";
        var refused = await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = mappings });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("everyone in \"Bosses\" becomes an Admin", refused.Message, StringComparison.Ordinal);
        Assert.Contains("giveAdminRights: true", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bosses", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString()!, StringComparison.Ordinal);

        (await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = mappings, giveAdminRights = true })).AssertSuccess("Config items updated");
        Assert.Contains("Bosses", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString()!, StringComparison.Ordinal);

        // Without the one that waits, a group both find counts by the other one.
        refused = await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = """{"family":3,"Bosses":0}""" });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("/Crew", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_two_rows_for_a_widget_the_one_the_homepage_shows_is_read_and_written()
    {
        using var factory = new HomePortFactory();
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin));
        HomepageItem stale = new() { Type = "unifi", Enabled = false, RequiredGroupId = GroupLevels.CoAdmin, Order = 50 };
        HomepageItem live = new() { Type = "unifi", Enabled = true, RequiredGroupId = GroupLevels.User, Order = 5 };
        await factory.UpdateAsync(async db =>
        {
            // The lower id has the higher order, so it isn't the one the homepage uses.
            db.HomepageItems.Add(stale);
            await db.SaveChangesAsync(Cancel);
            db.HomepageItems.Add(live);
            await db.SaveChangesAsync(Cancel);
        });

        var config = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.True(config.GetProperty("homepageUnifiEnabled").GetBoolean());
        Assert.Equal((4, 5), (config.GetProperty("homepageUnifiAuth").GetInt32(), config.GetProperty("homepageOrderunifi").GetInt32()));

        (await PutAsync(client, "/api/v2/config", new { homepageUnifiAuth = 2 })).AssertSuccess("Config items updated");

        var rows = await factory.QueryAsync(db => db.HomepageItems.AsNoTracking().Where(i => i.Type == "unifi").ToDictionaryAsync(i => i.Id, Cancel));
        Assert.Equal(GroupLevels.SuperUser, rows[live.Id].RequiredGroupId);
        Assert.Equal((false, GroupLevels.CoAdmin, 50), (rows[stale.Id].Enabled, rows[stale.Id].RequiredGroupId, rows[stale.Id].Order));

        // Moving the live row past the stale one keeps the live row in charge, and the leftover goes.
        (await PutAsync(client, "/api/v2/config", new { homepageOrderunifi = 60 })).AssertSuccess("Config items updated");
        config = (await GetAsync(client, "/api/v2/config")).Data;
        Assert.Equal((true, 2, 60), (config.GetProperty("homepageUnifiEnabled").GetBoolean(), config.GetProperty("homepageUnifiAuth").GetInt32(), config.GetProperty("homepageOrderunifi").GetInt32()));
        var left = Assert.Single(await factory.QueryAsync(db => db.HomepageItems.AsNoTracking().Where(i => i.Type == "unifi").ToListAsync(Cancel)));
        Assert.Equal((live.Id, true, GroupLevels.SuperUser, 60), (left.Id, left.Enabled, left.RequiredGroupId, left.Order));
    }

    [Fact]
    public void Every_mapped_default_survives_a_round_trip_through_the_map()
    {
        foreach (var rule in SettingsMap.Settings.Where(r => r.Default is not null))
        {
            var stored = SettingsMap.ToSetting(rule, rule.Default, out var valid);
            var again = SettingsMap.ToSetting(rule, ConfigUpdate.Raw(SettingsMap.ToConfigValue(rule, stored)), out var validAgain);

            Assert.True(valid && validAgain, rule.Key);
            Assert.Equal(stored.ToJsonString(), again.ToJsonString());
        }
    }
}
