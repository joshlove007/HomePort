using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

public sealed class OidcEndpointTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Providers_lists_enabled_providers_or_an_empty_array()
    {
        using var client = _test.Client();
        using (var none = await GetJsonAsync(client, "/api/v2/oidc/providers"))
        {
            Assert.Equal(JsonValueKind.Array, Data(none).ValueKind);
        }

        await _test.ConfigureAsync("entra");
        using var some = await GetJsonAsync(client, "/api/v2/oidc/providers");

        Assert.Equal("""{"entra":{"name":"Microsoft","enabled":true}}""", Data(some).GetRawText());
    }

    [Fact]
    public async Task Authorize_answers_organizr_errors_when_off_or_unknown()
    {
        using var client = _test.Client();
        using (var off = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
            Assert.Contains("OIDC is not enabled", await off.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        await _test.ConfigureAsync();
        using var unknown = await client.GetAsync(new Uri("/api/v2/oidc/authentik/authorize", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("Provider not enabled: authentik", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_route_needs_co_admin_and_reports_the_issuer()
    {
        await _test.ConfigureAsync();
        using var anonymous = _test.Client();
        using (var refused = await anonymous.GetAsync(new Uri("/api/v2/oidc/keycloak/test", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        using var admin = await SignedInAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        using var ok = await GetJsonAsync(admin, "/api/v2/oidc/keycloak/test");
        using var unknown = await admin.GetAsync(new Uri("/api/v2/oidc/nope/test", UriKind.Relative), Ct);
        using var unconfigured = await admin.GetAsync(new Uri("/api/v2/oidc/authentik/test", UriKind.Relative), Ct);

        Assert.Equal("OIDC connection successful - Issuer: https://idp.test", ok.RootElement.GetProperty("response").GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unconfigured.StatusCode);
    }

    [Fact]
    public async Task Sign_in_buttons_point_at_the_compat_authorize_route_and_keep_the_return_url()
    {
        await _test.ConfigureAsync("synology");
        var http = new DefaultHttpContext { RequestServices = _test.App.Services.CreateScope().ServiceProvider };
        http.Request.QueryString = new QueryString("?rd=%2Ftabs%2Fplex");

        var buttons = await _test.App.Services.GetRequiredService<SignInHooks>().GetButtonsAsync(http, Ct);

        var button = Assert.Single(buttons);
        Assert.Equal(("oidc:synology", "Sign in with Synology", "/api/v2/oidc/synology/authorize?rd=%2Ftabs%2Fplex"), (button.Key, button.Label, button.StartUrl));
    }

    [Fact]
    public async Task An_admin_links_sso_from_their_session_and_can_then_sign_in_with_it()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        using var signedIn = await SignedInAsync(admin);

        // The link carries the ticket the page gives once it's confirmed (OidcLinkTickets).
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == admin.Id).Select(s => s.Id).SingleAsync(Ct));
        var ticket = OidcLinkTickets.Issue(_test.App.Services.GetRequiredService<IMemoryCache>(), session, admin.SecurityStamp, "keycloak", from: AccountLinkEndpoints.FromSingleSignOn);
        using var start = await signedIn.GetAsync(new Uri($"/oidc/keycloak/link?ticket={ticket}", UriKind.Relative), Ct);
        var authorizeUrl = start.Headers.Location!;
        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        using var found = await signedIn.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={state}", UriKind.Relative), Ct);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
        using var linked = await AccountLinkTests.SaveAsync(signedIn, found.Headers.Location!);

        Assert.Equal("/admin/oidc", linked.Headers.Location!.ToString());
        Assert.Equal(admin.Id, (await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct))).UserId);

        using var fresh = _test.Client();
        using var response = await _test.SignInAsync(fresh);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(admin.Id, Assert.Single(_test.SignIns).User.Id);
    }

    [Fact]
    public async Task Admin_pages_render_and_warn_about_an_expiring_secret()
    {
        await _test.ConfigureAsync("synology", provider: p => p.ClientSecretExpires = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var admin = await SignedInAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        var home = await admin.GetStringAsync(new Uri("/admin", UriKind.Relative), Ct);
        var overview = await admin.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct);
        var entra = await admin.GetStringAsync(new Uri("/admin/oidc/entra", UriKind.Relative), Ct);

        Assert.Contains("The client secret for Synology expires on", home, StringComparison.Ordinal);
        Assert.Contains("Single sign-on", overview, StringComparison.Ordinal);
        Assert.Contains("http://localhost/api/v2/oidc/entra/callback", entra, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeIdp.ClientSecret, await admin.GetStringAsync(new Uri("/admin/oidc/synology", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_entra_certificate_downloads_without_its_private_key()
    {
        using var admin = await SignedInAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        using (var missing = await admin.GetAsync(new Uri(OidcEndpoints.CertificatePath, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        var created = _test.App.Services.GetRequiredService<EntraCertificate>().Create();
        var bytes = await admin.GetByteArrayAsync(new Uri(OidcEndpoints.CertificatePath, UriKind.Relative), Ct);
        using var downloaded = X509CertificateLoader.LoadCertificate(bytes);

        Assert.Equal(created.Thumbprint, downloaded.Thumbprint);
        Assert.False(downloaded.HasPrivateKey);
        Assert.True(File.Exists(Path.Combine(_test.App.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath, "keys", EntraCertificate.FileName)));

        using var user = await SignedInAsync(await _test.AddUserAsync("someone", GroupLevels.User));
        using var refused = await user.GetAsync(new Uri(OidcEndpoints.CertificatePath, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Settings_written_by_the_organizr_importer_work_as_they_are()
    {
        // The JSON shapes docs/import.md describes: Organizr's values, empty text as "", mappings with string ids.
        await _test.WithDbAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "oidc",
                Updated = DateTime.UtcNow,
                Json = """{"enabled":true,"autoRedirect":false,"autoRedirectProvider":"","autoRedirectLogoutUrl":"","autoCreateUsers":true,"linkExistingUsers":true,"defaultGroupId":4,"groupClaim":"groups","groupMappings":{"NAS Power":"3"},"groupMappingMode":"first","updateGroupsOnLogin":false}""",
            });
            db.Settings.Add(new SettingsSection
            {
                Name = "oidc.synology",
                Updated = DateTime.UtcNow,
                Json = $$"""{"enabled":true,"name":"Synology","clientId":"{{FakeIdp.ClientId}}","discoveryUrl":"{{FakeIdp.DiscoveryUrl}}","scopes":["openid","email","groups"],"groupClaim":"","groupMappings":{},"updateGroupsOnLogin":"global"}""",
            });
            db.Settings.Add(new SettingsSection { Name = "signin", Updated = DateTime.UtcNow, Json = """{"layout":"sso_first","rememberMeDays":30}""" });
            return await db.SaveChangesAsync(Ct);
        });
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("oidc.synology.clientSecret", FakeIdp.ClientSecret, Ct);
        }

        _test.Idp.Claims = new() { ["sub"] = "syno-1", ["username"] = "erin", ["groups"] = new[] { "NAS Power" } };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, "synology");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var other = _test.Client();
        Assert.Equal("openid email groups", QueryHelpers.ParseQuery((await OidcTestApp.StartAsync(other, "synology")).Query)["scope"].ToString());
        var user = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "erin", Ct));
        Assert.Equal(GroupLevels.PowerUser, user.GroupId);
        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));
        Assert.InRange((session.Expires - session.Created).TotalDays, 29.9, 30.1);
    }

    [Fact]
    public void Expiry_warnings_start_30_days_ahead()
    {
        var settings = new OidcConfig(new OidcSettings(), new Dictionary<string, OidcProviderSettings>
        {
            ["synology"] = new() { Enabled = true, ClientSecretExpires = "2027-01-31" },
            ["keycloak"] = new() { Enabled = true, ClientSecretExpires = "2027-03-01" },
            ["authentik"] = new() { Enabled = false, ClientSecretExpires = "2027-01-02" },
            ["zitadel"] = new() { Enabled = true, ClientSecretExpires = string.Empty },
            // A public client has no secret; a date left from before is ignored.
            ["pocketid"] = new() { Enabled = true, ClientAuth = OidcProviderSettings.AuthNone, ClientSecretExpires = "2027-01-05" },
        });

        var due = OidcExpiry.Due(settings, null, new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var launch = OidcExpiry.ForLaunch(settings, new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc));

        Assert.Equal([("synology", 30)], due.Select(w => (w.ProviderId, w.DaysLeft)));
        Assert.Equal(["synology", "keycloak"], launch.Keys);
    }

    private async Task<HttpClient> SignedInAsync(User user)
    {
        var client = _test.Client();
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static JsonElement Data(JsonDocument document) => document.RootElement.GetProperty("response").GetProperty("data");
}
