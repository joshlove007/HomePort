using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>PUT /api/v2/config never lets anyone past what the settings pages allow: Admin-only keys and the credential binding rule.</summary>
public sealed class ConfigTrustTests(HomePortFactory factory) : IClassFixture<HomePortFactory>, IAsyncLifetime
{
    private readonly HomePortFactory _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // One host for the class: every case starts from its settings and secrets as they were at start.
    public async ValueTask InitializeAsync() => await _factory.RestoreSettingsAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<HttpClient> SignedInAsync(int groupId) => await Confirmed.ClientAsync(_factory, await _factory.AddUserAsync(Unique("trust"), groupId));

    private async Task<string?> SecretAsync(string name)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Cancel);
    }

    private static Task<CompatResult> PutAsync(HttpClient client, string key, JsonNode? value) =>
        CompatCalls.PutAsync(client, "/api/v2/config", new JsonObject { [key] = value });

    // Certificate checks for every app, mapped or not, plus what the Plex, SSO, sign-in, directory, OIDC and
    // forward-auth settings pages keep for Admins.
    public static TheoryData<string, string> AdminOnlyKeys => new()
    {
        { "speedtestDisableCertCheck", "true" },
        { "speedtestUseCustomCertificate", "true" },
        { "qBittorrentDisableCertCheck", "true" },
        { "unifiUseCustomCertificate", "true" },
        { "plexDisableCertCheck", "true" },
        { "jellyfinDisableCertCheck", "true" },
        { "overseerrUseCustomCertificate", "true" },
        { "sonarrDisableCertCheck", "true" },
        { "plexURL", "https://plex.example.test" },
        { "plexToken", "synthetic-token" },
        { "plexID", "synthetic-machine" },
        { "qBittorrentURL", "https://qbit.example.test" },
        { "unifiURL", "https://unifi.example.test" },
        { "jellyfinURL", "https://jellyfin.example.test" },
        { "overseerrURL", "https://seerr.example.test" },
        { "ssoJellyfin", "true" },
        { "oidcEnabled", "true" },
        { "oidcDefaultGroupId", "1" },
        { "oidcGroupMappings", """{"x":0}""" },
        { "oidcEntraClientId", "synthetic-client" },
        { "authType", "both" },
        { "authBackendHost", "ldaps://dc.example.test" },
        { "loginAttempts", "50" },
        { "traefikAuthEnable", "true" },
        { "organizrAPI", "abcdefghij0123456789" },
    };

    [Theory]
    [MemberData(nameof(AdminOnlyKeys))]
    public async Task Co_admins_cant_change_admin_only_keys_but_admins_can(string key, string value)
    {
        using var coAdmin = await SignedInAsync(GroupLevels.CoAdmin);
        using var admin = await SignedInAsync(GroupLevels.Admin);

        (await PutAsync(coAdmin, key, value)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.False(ConfigUpdate.CoAdminMay(key));

        (await PutAsync(admin, key, value)).AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task Co_admins_still_change_what_their_pages_allow()
    {
        using var coAdmin = await SignedInAsync(GroupLevels.CoAdmin);

        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { title = "Portal", speedtestURL = "https://speed.example.test", homepageUnifiEnabled = true, oidcAutoRedirect = true }))
            .AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task The_speedtest_widgets_certificate_options_are_for_admins_only()
    {
        using var coAdmin = await SignedInAsync(GroupLevels.CoAdmin);
        using var admin = await SignedInAsync(GroupLevels.Admin);
        async Task<HomePort.Integrations.Speedtest.SpeedtestSettings> StoredAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<SettingsStore>()
                .GetAsync<HomePort.Integrations.Speedtest.SpeedtestSettings>(HomePort.Web.Homepage.Widgets.Speedtest.SpeedtestWidget.SettingsSection, Cancel);
        }

        // As the widget's page does: a Co-Admin may change the address and title, not which certificates are trusted.
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { speedtestURL = "http://speedtest.lan:8080", speedtestHeader = "Internet" }))
            .AssertSuccess("Config items updated");
        foreach (var key in new[] { "speedtestDisableCertCheck", "speedtestUseCustomCertificate" })
        {
            (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new JsonObject { ["speedtestHeader"] = "Changed", [key] = true }))
                .AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }

        var afterCoAdmin = await StoredAsync();
        Assert.Equal(("http://speedtest.lan:8080", "Internet", false, false), (afterCoAdmin.Url, afterCoAdmin.Header, afterCoAdmin.DisableCertCheck, afterCoAdmin.UseCustomCertificate));
        // Unsaved properties read as the widget's own defaults.
        Assert.Equal(HomePort.Integrations.Speedtest.SpeedtestSettings.DefaultRefreshMs, (await GetAsync(admin, "/api/v2/config/homepageSpeedtestRefresh")).Data.GetInt32());

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { speedtestDisableCertCheck = true, speedtestUseCustomCertificate = true })).AssertSuccess("Config items updated");
        var afterAdmin = await StoredAsync();
        Assert.True(afterAdmin.DisableCertCheck && afterAdmin.UseCustomCertificate);
    }

    // The settings key holding the URL and the credential(s) sent to it.
    public static TheoryData<string, string> Credentials => new()
    {
        { "qBittorrentURL", "qBittorrentPassword" },
        { "unifiURL", "unifiPassword" },
        { "plexURL", "plexToken" },
        { "ombiURL", "ombiToken" },
        { "embyURL", "embyToken" },
        { "jellyfinURL", "jellyfinToken" },
        { "overseerrURL", "overseerrToken" },
        { "overseerrURL", "overseerrFallbackPassword" },
        { "sabnzbdURL", "sabnzbdToken" },
        { "nzbgetURL", "nzbgetPassword" },
        { "transmissionURL", "transmissionPassword" },
        { "delugeURL", "delugePassword" },
        { "rTorrentURL", "rTorrentPassword" },
        { "uTorrentURL", "uTorrentPassword" },
        { "jdownloaderURL", "jdownloaderPassword" },
    };

    [Theory]
    [MemberData(nameof(Credentials))]
    public async Task A_stored_credential_only_follows_a_new_url_when_its_sent_again(string urlKey, string secretKey)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://old.example.test", [secretKey] = "synthetic-original" }))
            .AssertSuccess("Config items updated");

        // Even an Admin (or the API key) has to send it again: settings alone never move a credential.
        var moved = await PutAsync(admin, urlKey, "https://evil.example.test");

        moved.AssertError(HttpStatusCode.UnprocessableEntity, $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.");
        // A padded mask is still the mask: it keeps the stored credential, so it doesn't count as sending it again.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://evil.example.test", [secretKey] = " ***Secure***\n" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.");
        Assert.Equal("synthetic-original", await SecretAsync(SecretName(secretKey)));
        Assert.Equal("https://old.example.test", (await GetAsync(admin, $"/api/v2/config/{urlKey}")).Data.GetString());
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://old.example.test/", [secretKey] = "***Secure***" }))
            .AssertSuccess("Config items updated");

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://new.example.test", [secretKey] = "synthetic-retyped" }))
            .AssertSuccess("Config items updated");
        Assert.Equal("synthetic-retyped", await SecretAsync(SecretName(secretKey)));

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://elsewhere.example.test", [secretKey] = "" }))
            .AssertSuccess("Config items updated");
        Assert.Null(await SecretAsync(SecretName(secretKey)));
    }

    [Theory]
    [InlineData("sso.jellyfin", "apiKeyFile", "jellyfinURL", "jellyfinDisableCertCheck", "jellyfinToken")]
    [InlineData("sso.seerr", "apiKeyFile", "overseerrURL", "overseerrDisableCertCheck", "overseerrToken")]
    [InlineData("sso.seerr", "fallbackPasswordFile", "overseerrURL", "overseerrUseCustomCertificate", "overseerrFallbackPassword")]
    public async Task A_credential_read_from_a_file_keeps_its_url_until_changed_on_the_admin_page(
        string section, string fileProperty, string urlKey, string certKey, string secretKey)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = section,
                Json = new JsonObject { ["url"] = "https://old.example.test", [fileProperty] = "file:/run/secrets/synthetic" }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        var refused = $"{section}.{fileProperty} reads a credential from a file, which would then go to another address or with a weaker " +
                      "certificate check. Change the URL and certificate options on the admin page instead.";

        (await PutAsync(admin, urlKey, "https://evil.example.test")).AssertError(HttpStatusCode.UnprocessableEntity, refused);
        // Sending the stored secret again doesn't help: the file wins at runtime.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://evil.example.test", [secretKey] = "synthetic-typed" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, refused);
        (await PutAsync(admin, certKey, true)).AssertError(HttpStatusCode.UnprocessableEntity, refused);

        Assert.Equal("https://old.example.test", (await GetAsync(admin, $"/api/v2/config/{urlKey}")).Data.GetString());
        (await PutAsync(admin, urlKey, "https://old.example.test")).AssertSuccess("Config items updated");
    }

    [Theory]
    // Jellyfin and Seerr send to the URL as entered (trimmed, one trailing slash added): another path is another route.
    [InlineData("jellyfinURL", "jellyfinToken", "https://old.example.test/media server/", "https://old.example.test/mediaserver/", false)]
    [InlineData("overseerrURL", "overseerrToken", "https://old.example.test/seerr/", "https://old.example.test/seerr//", false)]
    [InlineData("overseerrURL", "overseerrToken", "https://old.example.test/seerr", " https://old.example.test/seerr/ ", true)]
    // Homepage widgets drop spaces and trailing slashes themselves, so these reach the same address.
    [InlineData("unifiURL", "unifiPassword", "https://old.example.test/unifi/", "https://old.example.test/unifi//", true)]
    [InlineData("qBittorrentURL", "qBittorrentPassword", "https://old.example.test/q bit", "https://old.example.test/qbit/", true)]
    // SABnzbd only uses the first URL of a list: dot-segments after a comma mustn't make another address look the same.
    [InlineData("sabnzbdURL", "sabnzbdToken", "http://old.example.test/p", "http://old.example.test/q,/../p", false)]
    [InlineData("sabnzbdURL", "sabnzbdToken", "http://old.example.test/q,/../p", "http://old.example.test/p", false)]
    [InlineData("sabnzbdURL", "sabnzbdToken", "http://old.example.test/sab", "http://old.example.test/sab/, http://other.example.test", true)]
    public async Task A_url_counts_as_the_same_only_when_its_client_reaches_the_same_address(string urlKey, string secretKey, string stored, string changed, bool same)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = stored, [secretKey] = "synthetic-original" }))
            .AssertSuccess("Config items updated");

        var result = await PutAsync(admin, urlKey, changed);

        if (same)
        {
            result.AssertSuccess("Config items updated");
        }
        else
        {
            result.AssertError(HttpStatusCode.UnprocessableEntity, $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.");
        }
    }

    // Every binding whose URL may hold commas, and how its client reads them: "each" entry is a server (keys by
    // position), only the "first" entry is used, or the "whole" text is one URL.
    public static TheoryData<string, string, string> ListBindings => new()
    {
        { "sonarrURL", "sonarrToken", "each" },
        { "radarrURL", "radarrToken", "each" },
        { "lidarrURL", "lidarrToken", "each" },
        { "couchpotatoURL", "couchpotatoToken", "each" },
        { "sickrageURL", "sickrageToken", "each" },
        { "healthChecksURL", "healthChecksToken", "each" },
        { "piholeURL", "piholeToken", "each" },
        { "sabnzbdURL", "sabnzbdToken", "first" },
        { "tautulliURL", "tautulliApikey", "first" },
        { "unifiURL", "unifiPassword", "whole" },
        { "qBittorrentURL", "qBittorrentPassword", "whole" },
        { "plexURL", "plexToken", "whole" },
        { "embyURL", "embyToken", "whole" },
        { "ombiURL", "ombiToken", "whole" },
    };

    [Theory]
    [MemberData(nameof(ListBindings))]
    public async Task A_url_list_is_compared_as_its_client_reads_it(string urlKey, string secretKey, string reads)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        var again = $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.";
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "http://a.test/p,http://q.test", [secretKey] = "synthetic-a,synthetic-q" }))
            .AssertSuccess("Config items updated");

        // The same servers spelled differently (spaces, trailing slashes) are the same, entry by entry; for a client that
        // reads one URL, a slash inside the path (before the comma) is part of another address.
        (await PutAsync(admin, urlKey, reads == "whole" ? " http://a.test/p, http://q.test/ " : " http://a.test/p/ , http://q.test/"))
            .AssertSuccess("Config items updated");

        // Read as one URL, ".." swallows "evil.test" across the comma; per entry it's another server. A client that only
        // uses the first entry still sends the key to http://a.test/p, and one that reads the whole text as one URL
        // resolves the ".." too and so calls exactly the address it called before: for those two nothing moved.
        var dotSegments = await PutAsync(admin, urlKey, "http://a.test/p,http://evil.test/../q.test");
        if (reads == "each")
        {
            dotSegments.AssertError(HttpStatusCode.UnprocessableEntity, again);
        }
        else
        {
            dotSegments.AssertSuccess("Config items updated");
        }

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "http://a.test/p", [secretKey] = "synthetic-a" }))
            .AssertSuccess("Config items updated");
        // A dot-segment entry after a comma mustn't make another first address read like the stored one. Only a client
        // that reads the whole text as one URL really calls http://a.test/p/ with it.
        var hidden = await PutAsync(admin, urlKey, "http://a.test/q,/../p");
        if (reads == "whole")
        {
            hidden.AssertSuccess("Config items updated");
        }
        else
        {
            hidden.AssertError(HttpStatusCode.UnprocessableEntity, again);
            Assert.Equal("http://a.test/p", (await GetAsync(admin, $"/api/v2/config/{urlKey}")).Data.GetString());
        }
    }

    [Fact]
    public async Task Jellystat_s_key_follows_the_internal_url_when_there_is_one()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        var again = "Send jellyStatApikey again: with these changes it would go to another address or with a weaker certificate check.";
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            ["jellyStatURL"] = "https://stats.example.test", ["jellyStatInternalURL"] = "http://jellystat.lan:3000", ["jellyStatApikey"] = "synthetic-jellystat",
        })).AssertSuccess("Config items updated");

        // The server calls the internal URL, so the public one (only for people's browsers) may change...
        (await PutAsync(admin, "jellyStatURL", "https://elsewhere.example.test")).AssertSuccess("Config items updated");
        // ...but clearing the internal URL sends the key to the public one, which is a new address.
        (await PutAsync(admin, "jellyStatInternalURL", "")).AssertError(HttpStatusCode.UnprocessableEntity, again);
        (await PutAsync(admin, "jellyStatInternalURL", "http://evil.lan:3000")).AssertError(HttpStatusCode.UnprocessableEntity, again);
        Assert.Equal("synthetic-jellystat", await SecretAsync("homepage.jellystat.apiKey"));
    }
    [Fact]
    public async Task The_directory_bind_password_follows_neither_new_endpoints_nor_weaker_tls()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        var again = CredentialBindings.Message("ldapBindPassword");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            ["authBackendHost"] = "ldap://dc1.example.test, ldap://dc2.example.test", ["ldapTLS"] = true, ["ldapBindPassword"] = "synthetic-bind",
        })).AssertSuccess("Config items updated");

        // The same servers, tried in the same order on the same port.
        (await PutAsync(admin, "authBackendHost", "ldap://DC1.example.test:389, ldap://dc2.example.test")).AssertSuccess("Config items updated");
        // Another order tries another server first; another server is another directory.
        (await PutAsync(admin, "authBackendHost", "ldap://dc2.example.test, ldap://dc1.example.test")).AssertError(HttpStatusCode.UnprocessableEntity, again);
        (await PutAsync(admin, "authBackendHost", "ldap://dc1.example.test, ldap://evil.example.test")).AssertError(HttpStatusCode.UnprocessableEntity, again);
        // A plain bind would send the password in clear.
        (await PutAsync(admin, "ldapTLS", false)).AssertError(HttpStatusCode.UnprocessableEntity, again);
        // LDAPS on its default port 636 is another port; LDAPS on the same port only tightens TLS.
        (await PutAsync(admin, "authBackendHost", "ldaps://dc1.example.test, ldap://dc2.example.test")).AssertError(HttpStatusCode.UnprocessableEntity, again);
        (await PutAsync(admin, "authBackendHost", "ldaps://dc1.example.test:389, ldap://dc2.example.test")).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-bind", await SecretAsync("ldap.bindPassword"));
    }

    [Fact]
    public async Task The_sign_in_page_keeps_the_stored_bind_password_only_for_the_same_directory()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await settings.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Hosts = ["ldap://dc1.example.test"], UseStartTls = true }, Cancel);
        LdapSettings Form(string hosts, bool startTls = true, bool verify = true) =>
            new() { Enabled = true, Hosts = [hosts], UseStartTls = startTls, VerifyCertificate = verify, BaseDn = "dc=changed,dc=test" };
        Task<bool> MayKeepAsync(LdapSettings form, string? password = SecretStore.Masked) =>
            SigninSettingsPage.MayKeepBindPasswordAsync(settings, secrets, form, password, Cancel);

        // Nothing stored yet: nothing to protect.
        Assert.True(await MayKeepAsync(Form("ldap://evil.example.test")));

        await secrets.SetAsync(LdapSettings.BindPasswordSecret, "synthetic-bind", Cancel);
        Assert.True(await MayKeepAsync(Form("ldap://DC1.example.test:389")));
        Assert.False(await MayKeepAsync(Form("ldap://evil.example.test")));
        Assert.False(await MayKeepAsync(Form("ldap://dc1.example.test", startTls: false)));
        Assert.False(await MayKeepAsync(Form("ldap://dc1.example.test", verify: false)));
        Assert.False(await MayKeepAsync(Form("ldap://evil.example.test"), password: null));
        // Typed again or cleared, the change is fine.
        Assert.True(await MayKeepAsync(Form("ldap://evil.example.test"), password: "synthetic-other"));
        Assert.True(await MayKeepAsync(Form("ldap://evil.example.test"), password: string.Empty));
    }

    [Fact]
    public async Task The_connection_test_binds_with_a_copy_checked_before_the_stored_password_is_read()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await settings.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Hosts = ["ldap://dc1.example.test"], UseStartTls = true }, Cancel);
        await secrets.SetAsync(LdapSettings.BindPasswordSecret, "synthetic-bind", Cancel);
        var live = new LdapSettings { Enabled = true, Hosts = ["ldap://dc1.example.test"], UseStartTls = true };

        var test = await SigninSettingsPage.ConnectionTestAsync(db, settings, secrets, live, SecretStore.Masked, Cancel);

        Assert.NotNull(test);
        Assert.Equal("synthetic-bind", test.Value.BindPassword);
        // The page's form may change while the test runs; what the test binds with may not.
        Assert.NotSame(live, test.Value.Ldap);
        live.UseStartTls = false;
        Assert.True(test.Value.Ldap.UseStartTls);

        Assert.Null(await SigninSettingsPage.ConnectionTestAsync(db, settings, secrets, live, SecretStore.Masked, Cancel));
        var typed = await SigninSettingsPage.ConnectionTestAsync(db, settings, secrets, live, "synthetic-typed", Cancel);
        Assert.Equal("synthetic-typed", typed!.Value.BindPassword);
        Assert.NotSame(live, typed.Value.Ldap);
    }

    [Theory]
    // An entry without a host is skipped by the directory client, so the next one decides the port.
    [InlineData("ldap://dc.example.test", "file:///ignored,ldap://dc.example.test:1389", false)]
    [InlineData("ldap://dc.example.test", "file:///ignored,ldap://dc.example.test", true)]
    // Default and explicit ports: 389 plain, 636 with LDAPS.
    [InlineData("ldap://dc.example.test", "ldap://dc.example.test:389", true)]
    [InlineData("ldap://dc.example.test", "ldap://dc.example.test:1389", false)]
    [InlineData("ldaps://dc.example.test", "ldaps://dc.example.test:636", true)]
    [InlineData("ldaps://dc.example.test", "ldaps://dc.example.test:3269", false)]
    [InlineData("ldaps://dc.example.test", "ldaps://dc.example.test, ldaps://evil.example.test", false)]
    public async Task Directory_hosts_count_as_the_same_only_with_the_same_endpoints(string stored, string changed, bool same)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["authBackendHost"] = stored, ["ldapBindPassword"] = "synthetic-bind" }))
            .AssertSuccess("Config items updated");

        var result = await PutAsync(admin, "authBackendHost", changed);

        if (same)
        {
            result.AssertSuccess("Config items updated");
        }
        else
        {
            result.AssertError(HttpStatusCode.UnprocessableEntity, CredentialBindings.Message("ldapBindPassword"));
        }
    }
    [Theory]
    [InlineData("oidcEntraDiscoveryUrl", "oidcEntraClientSecret", "oidc.entra.clientSecret")]
    [InlineData("oidcSynologyDiscoveryUrl", "oidcSynologyClientSecret", "oidc.synology.clientSecret")]
    public async Task An_oidc_client_secret_follows_a_new_discovery_url_only_when_sent_again(string urlKey, string secretKey, string secretName)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://idp.example.test/.well-known/openid-configuration", [secretKey] = "synthetic-client" }))
            .AssertSuccess("Config items updated");

        (await PutAsync(admin, urlKey, "https://evil.example.test/.well-known/openid-configuration"))
            .AssertError(HttpStatusCode.UnprocessableEntity, CredentialBindings.Message(secretKey));
        Assert.Equal("synthetic-client", await SecretAsync(secretName));
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [urlKey] = "https://new.example.test/.well-known/openid-configuration", [secretKey] = "synthetic-new" }))
            .AssertSuccess("Config items updated");
    }

    [Fact]
    public async Task Entra_s_tenant_moves_its_client_secret_too()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["oidcEntraTenantId"] = "contoso.example", ["oidcEntraClientSecret"] = "synthetic-client" }))
            .AssertSuccess("Config items updated");

        // Without a discovery URL, the tenant decides where sign-in sends the secret.
        (await PutAsync(admin, "oidcEntraTenantId", "fabrikam.example")).AssertError(HttpStatusCode.UnprocessableEntity, CredentialBindings.Message("oidcEntraClientSecret"));
    }

    [Theory]
    [InlineData("oidc.synology", "oidcSynologyClientId", "other")]
    [InlineData("oidc.synology", "oidcSynologyDiscoveryUrl", "https://other.example.test/.well-known/openid-configuration")]
    [InlineData("oidc.entra", "oidcEntraClientId", "other")]
    [InlineData("oidc.entra", "oidcEntraTenantId", "fabrikam.example")]
    [InlineData("oidc.entra", "oidcEntraDiscoveryUrl", "https://other.example.test/.well-known/openid-configuration")]
    public async Task What_a_provider_was_trusted_with_goes_off_with_another_address_tenant_or_client(string section, string key, string value)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        await SaveTrustedAsync(section);
        var secretKey = section == "oidc.entra" ? "oidcEntraClientSecret" : "oidcSynologyClientSecret";

        // The same provider keeps it all.
        (await PutAsync(admin, section == "oidc.entra" ? "oidcEntraName" : "oidcSynologyName", "Work")).AssertSuccess("Config items updated");
        Assert.Equal((true, true, true, "strong"), await TrustAsync(section));
        Assert.Null(await ChangedAsync());

        var before = DateTime.UtcNow;
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { [key] = value, [secretKey] = "synthetic-client" })).AssertSuccess("Config items updated");

        Assert.Equal((false, false, false, string.Empty), await TrustAsync(section));
        Assert.InRange((await ChangedAsync())!.Value, before, DateTime.UtcNow);
        await using var scope = _factory.Services.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.Where(a => a.Action == "config.update").OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Cancel);
        Assert.Contains($"switched off with it: {section}: trusting its two-factor, linking Admin and Co-Admin accounts automatically", detail, StringComparison.Ordinal);

        async Task<DateTime?> ChangedAsync()
        {
            await using var settings = _factory.Services.CreateAsyncScope();
            return (await settings.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(section, Cancel)).ConnectionChanged;
        }
    }

    [Theory]
    [InlineData("0A1B2C3D-0000-4000-8000-00000000ABCD", true)]
    [InlineData("0a1b2c3d-0000-4000-8000-00000000abce", false)]
    public async Task The_same_microsoft_tenant_id_in_capitals_keeps_what_was_trusted(string tenant, bool keeps)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        await SaveTrustedAsync("oidc.entra", "0a1b2c3d-0000-4000-8000-00000000abcd");

        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["oidcEntraTenantId"] = tenant, ["oidcEntraClientSecret"] = "synthetic-client" })).AssertSuccess("Config items updated");

        Assert.Equal(keeps ? (true, true, true, "strong") : (false, false, false, string.Empty), await TrustAsync("oidc.entra"));
    }

    [Fact]
    public async Task A_first_setup_through_the_config_api_starts_with_the_defaults()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);

        // All at once, or in two steps.
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["oidcSynologyClientId"] = "home", ["oidcSynologyDiscoveryUrl"] = "https://nas.example.test/.well-known/openid-configuration" }))
            .AssertSuccess("Config items updated");
        (await PutAsync(admin, "oidcEntraTenantId", "contoso.example")).AssertSuccess("Config items updated");
        (await PutAsync(admin, "oidcEntraClientId", "home")).AssertSuccess("Config items updated");

        Assert.Equal((true, false, false, string.Empty), await TrustAsync("oidc.synology"));
        Assert.Equal((true, false, false, string.Empty), await TrustAsync("oidc.entra"));
    }

    private async Task SaveTrustedAsync(string section, string tenant = "contoso.example")
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, new OidcProviderSettings
        {
            TenantId = section == "oidc.entra" ? tenant : string.Empty, ClientId = "home",
            DiscoveryUrl = section == "oidc.entra" ? string.Empty : "https://nas.example.test/.well-known/openid-configuration",
            TrustProviderTwoFactor = true, LinkAdmins = true, TrustUsernames = true, TwoFactorAcr = "strong",
        }, Cancel);
    }

    [Fact]
    public async Task The_provider_the_sign_in_page_goes_straight_to_keeps_its_secret()
    {
        var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            ["oidcEnabled"] = true, ["oidcEntraEnabled"] = true, ["oidcEntraTenantId"] = "contoso.example", ["oidcEntraClientId"] = "homeport", ["oidcEntraClientSecret"] = "synthetic-client",
            ["oidcAutoRedirect"] = true, ["oidcAutoRedirectProvider"] = "entra",
        })).AssertSuccess("Config items updated");

        var refused = await PutAsync(admin, "oidcEntraClientSecret", string.Empty);

        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("goes straight to", refused.Message, StringComparison.Ordinal);
        Assert.Equal("synthetic-client", await SecretAsync("oidc.entra.clientSecret"));
        (await PutAsync(admin, "oidcAutoRedirect", false)).AssertSuccess("Config items updated");
        (await PutAsync(admin, "oidcEntraClientSecret", string.Empty)).AssertSuccess("Config items updated");

        // Read from a file that isn't there, also for a provider the same change switches on.
        await _factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var entra = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("entra"), Cancel);
            (entra.Enabled, entra.ClientSecretFile) = (false, SecretStore.FileReferencePrefix + Path.Combine(_factory.SecretFilesPath, "not-there-" + Guid.NewGuid().ToString("N")));
            await store.SaveAsync(OidcProviderSettings.SectionFor("entra"), entra, Cancel);
        });
        var unread = await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject { ["oidcEntraEnabled"] = true, ["oidcAutoRedirect"] = true });
        Assert.Equal(HttpStatusCode.Conflict, unread.Status);
        Assert.Contains("goes straight to", unread.Message, StringComparison.Ordinal);
    }

    private async Task<(bool, bool, bool, string)> TrustAsync(string section)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(section, Cancel);
        return (saved.TrustProviderTwoFactor, saved.LinkAdmins, saved.TrustUsernames, saved.TwoFactorAcr);
    }

    [Fact]
    public async Task An_oidc_client_secret_read_from_a_file_keeps_its_discovery_url()
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "oidc.synology",
                Json = new JsonObject { ["discoveryUrl"] = "https://nas.example.test/.well-known/openid-configuration", ["clientSecretFile"] = "file:/run/secrets/synthetic" }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });

        (await PutAsync(admin, "oidcSynologyDiscoveryUrl", "https://evil.example.test/.well-known/openid-configuration"))
            .AssertError(HttpStatusCode.UnprocessableEntity, CredentialBindings.FileMessage("oidc.synology", "clientSecretFile"));
    }

    // The URL, secret and certificate option keys of every binding that has certificate options in the config.
    public static TheoryData<string, string, string> CertificateBindings => new()
    {
        { "qBittorrentURL", "qBittorrentPassword", "qBittorrent" },
        { "unifiURL", "unifiPassword", "unifi" },
        { "plexURL", "plexToken", "plex" },
        { "ombiURL", "ombiToken", "ombi" },
        { "embyURL", "embyToken", "emby" },
        { "sonarrURL", "sonarrToken", "sonarr" },
        { "radarrURL", "radarrToken", "radarr" },
        { "lidarrURL", "lidarrToken", "lidarr" },
        { "sabnzbdURL", "sabnzbdToken", "sabnzbd" },
        { "nzbgetURL", "nzbgetPassword", "nzbget" },
        { "transmissionURL", "transmissionPassword", "transmission" },
        { "delugeURL", "delugePassword", "deluge" },
        { "rTorrentURL", "rTorrentPassword", "rTorrent" },
        { "uTorrentURL", "uTorrentPassword", "uTorrent" },
        { "jdownloaderURL", "jdownloaderPassword", "jdownloader" },
        { "tautulliURL", "tautulliApikey", "tautulli" },
        { "healthChecksURL", "healthChecksToken", "healthChecks" },
        { "jellyfinURL", "jellyfinToken", "jellyfin" },
        { "overseerrURL", "overseerrToken", "overseerr" },
    };

    [Theory]
    [MemberData(nameof(CertificateBindings))]
    public async Task Turning_the_custom_ca_on_after_no_check_keeps_the_credential(string urlKey, string secretKey, string prefix)
    {
        using var admin = await SignedInAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new JsonObject
        {
            [urlKey] = "https://app.example.test", [secretKey] = "synthetic-original", [$"{prefix}DisableCertCheck"] = true, [$"{prefix}UseCustomCertificate"] = false,
        })).AssertSuccess("Config items updated");

        // Skipping the check wins over the CA, so switching the CA on first changes nothing; dropping the skip then tightens it.
        (await PutAsync(admin, $"{prefix}UseCustomCertificate", true)).AssertSuccess("Config items updated");
        (await PutAsync(admin, $"{prefix}DisableCertCheck", false)).AssertSuccess("Config items updated");
        (await PutAsync(admin, $"{prefix}DisableCertCheck", true))
            .AssertError(HttpStatusCode.UnprocessableEntity, $"Send {secretKey} again: with these changes it would go to another address or with a weaker certificate check.");
        Assert.Equal("synthetic-original", await SecretAsync(SecretName(secretKey)));
    }

    [Fact]
    public async Task Loosening_the_certificate_check_needs_the_credential_tightening_doesnt()
    {
        var apiKey = await CompatKeysAsync();
        using var client = _factory.AnonymousClient();
        (await PutWithKeyAsync(client, apiKey, new JsonObject
        {
            ["unifiURL"] = "https://unifi.example.test", ["unifiPassword"] = "synthetic-unifi", ["unifiDisableCertCheck"] = false, ["unifiUseCustomCertificate"] = false,
        })).AssertSuccess("Config items updated");

        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiDisableCertCheck"] = true }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send unifiPassword again: with these changes it would go to another address or with a weaker certificate check.");
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiUseCustomCertificate"] = true }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send unifiPassword again: with these changes it would go to another address or with a weaker certificate check.");

        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiDisableCertCheck"] = true, ["unifiPassword"] = "synthetic-unifi" })).AssertSuccess("Config items updated");
        // From no check at all to checking against the uploaded CA: tighter, so the credential stays.
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiDisableCertCheck"] = false, ["unifiUseCustomCertificate"] = true })).AssertSuccess("Config items updated");
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiDisableCertCheck"] = true }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Send unifiPassword again: with these changes it would go to another address or with a weaker certificate check.");
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiUseCustomCertificate"] = false })).AssertSuccess("Config items updated");
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiDisableCertCheck"] = false })).AssertSuccess("Config items updated");
        (await PutWithKeyAsync(client, apiKey, new JsonObject { ["unifiURL"] = "" })).AssertSuccess("Config items updated");
        Assert.Equal("synthetic-unifi", await SecretAsync("homepage.unifi.password"));
    }

    private async Task<string> CompatKeysAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HomePort.Web.Auth.CompatKeys>().GenerateApiKeyAsync(Cancel);
    }

    private static Task<CompatResult> PutWithKeyAsync(HttpClient client, string apiKey, JsonObject body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v2/config", UriKind.Relative)) { Content = System.Net.Http.Json.JsonContent.Create(body) };
        request.Headers.Add("Token", apiKey);
        return SendAsync(client, request);
    }

    private static string SecretName(string key) => Array.Find(HomePort.Import.SettingsMap.Secrets, rule => rule.Key == key)!.Name;
}
