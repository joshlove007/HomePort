using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Settings;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>PUT /api/v2/config never lets anyone past what the settings pages allow: Admin-only keys and the credential binding rule.</summary>
public sealed class ConfigTrustTests : IDisposable
{
    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private async Task<HttpClient> SignedInAsync(int groupId) => await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("trust"), groupId));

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
