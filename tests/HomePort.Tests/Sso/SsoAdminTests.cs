using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Sso;

public sealed class SsoAdminTests : IClassFixture<SsoFixture>
{
    private const string PluginPath = "/api/v2/sso/jellyfin/plugin";
    private const string PluginsJson = """[{"Name":"Other","Version":"1.0","Id":"11111111-2222-3333-4444-555555555555","Status":"Active"},{"Name":"Organizr SSO","Version":"1.2.0.0","Id":"00f007bb3e0e4c7ba3b1b7f1dd19e0c0","Status":"Active"}]""";

    private readonly SsoFixture _app;

    public SsoAdminTests(SsoFixture app) => _app = app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IServiceScopeFactory Scopes => _app.Factory.Services.GetRequiredService<IServiceScopeFactory>();

    private static async Task<JsonElement> EnvelopeAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("response");

    private void HealthyInstall(string sessionsJson = "[]")
    {
        _app.Jellyfin.On("GET /Repositories", _ => FakeApp.Json("""[{"Name":"Jellyfin Stable","Url":"https://repo.jellyfin.org/manifest.json","Enabled":true}]"""));
        _app.Jellyfin.On("POST /Repositories", _ => FakeApp.Status(HttpStatusCode.NoContent));
        _app.Jellyfin.On("POST /Packages/Installed/HomePort%20SSO", _ => FakeApp.Status(HttpStatusCode.NoContent));
        _app.Jellyfin.On("GET /System/Info", _ => FakeApp.Json("""{"ServerName":"Media","Version":"10.11.0","HasPendingRestart":true}"""));
        _app.Jellyfin.On("GET /Sessions", _ => FakeApp.Json(sessionsJson));
        _app.Jellyfin.On("POST /System/Restart", _ => FakeApp.Status(HttpStatusCode.NoContent));
    }

    [Fact]
    public async Task Plugin_status_reports_whether_the_plugin_is_installed()
    {
        await _app.ResetAsync();
        _app.Jellyfin.On("GET /Plugins", _ => FakeApp.Json(PluginsJson));
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync("status-coadmin", groupId: GroupLevels.CoAdmin));

        using var installed = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        var envelope = await EnvelopeAsync(installed);

        Assert.Equal(HttpStatusCode.OK, installed.StatusCode);
        Assert.Equal("Organizr SSO 1.2.0.0 is installed (Active)", envelope.GetProperty("message").GetString());
        Assert.True(envelope.GetProperty("data").GetProperty("installed").GetBoolean());
        Assert.Contains($"Token=\"{SsoFixture.ApiKey}\"", _app.Jellyfin.Single("GET /Plugins").Header("Authorization"), StringComparison.Ordinal);

        _app.Jellyfin.On("GET /Plugins", _ => FakeApp.Json("[]"));
        using var missing = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        Assert.False((await EnvelopeAsync(missing)).GetProperty("data").GetProperty("installed").GetBoolean());

        _app.Jellyfin.On("GET /Plugins", _ => FakeApp.Status(HttpStatusCode.Unauthorized));
        using var refused = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        Assert.Equal("Jellyfin did not accept the API key (401)", (await EnvelopeAsync(refused)).GetProperty("message").GetString());

        // Something that isn't Jellyfin answering 200 with a web page.
        _app.Jellyfin.On("GET /Plugins", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>login</html>", System.Text.Encoding.UTF8, "text/html") });
        using var unreadable = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        var unreadableEnvelope = await EnvelopeAsync(unreadable);
        Assert.Equal(HttpStatusCode.InternalServerError, unreadable.StatusCode);
        Assert.Equal("error", unreadableEnvelope.GetProperty("result").GetString());
        Assert.Equal("Jellyfin's list of plugins couldn't be read", unreadableEnvelope.GetProperty("message").GetString());
        var direct = await _app.WithScopeAsync(services => JellyfinPlugin.StatusAsync(services, Ct));
        Assert.Equal(StatusCodes.Status500InternalServerError, direct.Status);
    }

    [Theory]
    [InlineData("Organizr SSO")]
    [InlineData("HomePort SSO")]
    public async Task Plugin_status_finds_the_plugin_by_its_guid_under_the_old_and_the_new_name(string name)
    {
        await _app.ResetAsync();
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync($"name-coadmin-{name.Split(' ')[0]}", groupId: GroupLevels.CoAdmin));

        _app.Jellyfin.On("GET /Plugins", _ => FakeApp.Json($$"""[{"Name":"{{name}}","Version":"1.1.0.0","Id":"00f007bb3e0e4c7ba3b1b7f1dd19e0c0","Status":"Active"}]"""));
        using var installed = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        var envelope = await EnvelopeAsync(installed);
        Assert.True(envelope.GetProperty("data").GetProperty("installed").GetBoolean());
        Assert.Equal($"{name} 1.1.0.0 is installed (Active)", envelope.GetProperty("message").GetString());

        // The name alone isn't enough: another plugin could use it.
        _app.Jellyfin.On("GET /Plugins", _ => FakeApp.Json($$"""[{"Name":"{{name}}","Version":"1.1.0.0","Id":"11111111-2222-3333-4444-555555555555","Status":"Active"}]"""));
        using var impostor = await coAdmin.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        Assert.False((await EnvelopeAsync(impostor)).GetProperty("data").GetProperty("installed").GetBoolean());
    }

    [Theory]
    [InlineData(JellyfinSsoSettings.FormerPluginRepository)]
    [InlineData(" HTTPS://RAW.GITHUBUSERCONTENT.COM/joshlove007/jellyfin-plugin-organizr-sso/manifest/manifest.json ")]
    [InlineData("")]
    public void The_plugin_repository_from_before_the_rename_is_read_as_the_new_one(string saved)
    {
        Assert.Equal(JellyfinSsoSettings.DefaultPluginRepository, new JellyfinSsoSettings { PluginRepository = saved }.Repository);
        Assert.Equal("https://example.test/manifest.json", new JellyfinSsoSettings { PluginRepository = " https://example.test/manifest.json " }.Repository);
    }

    [Fact]
    public async Task Plugin_routes_need_a_co_admin_and_the_jellyfin_url_and_key()
    {
        await _app.ResetAsync();
        using var user = await _app.SignedInBrowserAsync(await _app.AddUserAsync("plugin-user"));
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync("plugin-coadmin", groupId: GroupLevels.CoAdmin));

        using var denied = await user.GetAsync(new Uri(PluginPath, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        await _app.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().RemoveAsync(JellyfinSsoSettings.ApiKeySecret, Ct);
            return true;
        });
        using var unconfigured = await coAdmin.PostAsync(new Uri(PluginPath, UriKind.Relative), null, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unconfigured.StatusCode);
        Assert.Equal(JellyfinPlugin.NotConfigured, (await EnvelopeAsync(unconfigured)).GetProperty("message").GetString());
        Assert.Empty(_app.Jellyfin.Requests);
    }

    [Fact]
    public async Task Installing_adds_the_repository_installs_and_restarts_jellyfin()
    {
        await _app.ResetAsync();
        HealthyInstall();
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync("install-coadmin", groupId: GroupLevels.CoAdmin));

        using var response = await coAdmin.PostAsync(new Uri(PluginPath, UriKind.Relative), null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("HomePort SSO is installed and Jellyfin is restarting.", (await EnvelopeAsync(response)).GetProperty("message").GetString());
        using var repositories = JsonDocument.Parse(_app.Jellyfin.Single("POST /Repositories").Body!);
        Assert.Equal(
            ["https://repo.jellyfin.org/manifest.json", JellyfinSsoSettings.DefaultPluginRepository],
            repositories.RootElement.EnumerateArray().Select(r => r.GetProperty("Url").GetString()));
        Assert.Equal("HomePort SSO", repositories.RootElement[1].GetProperty("Name").GetString());
        var install = _app.Jellyfin.Single("POST /Packages/Installed/HomePort%20SSO");
        Assert.Equal(
            "?assemblyGuid=00f007bb-3e0e-4c7b-a3b1-b7f1dd19e0c0&repositoryUrl=" + Uri.EscapeDataString(JellyfinSsoSettings.DefaultPluginRepository),
            install.Url.Query);
        Assert.True(_app.Jellyfin.Called("POST /System/Restart"));
    }

    [Fact]
    public async Task Installing_while_someone_watches_leaves_jellyfin_running_and_a_known_repository_alone()
    {
        await _app.ResetAsync();
        HealthyInstall("""[{"NowPlayingItem":{"Name":"A film"}}]""");
        _app.Jellyfin.On("GET /Repositories", _ => FakeApp.Json($$"""[{"Name":"HomePort SSO","Url":"{{JellyfinSsoSettings.DefaultPluginRepository.ToUpperInvariant()}}","Enabled":true}]"""));
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync("watching-coadmin", groupId: GroupLevels.CoAdmin));

        using var response = await coAdmin.PostAsync(new Uri(PluginPath, UriKind.Relative), null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(_app.Jellyfin.Called("POST /Repositories"));
        Assert.False(_app.Jellyfin.Called("POST /System/Restart"));
        Assert.True(_app.Jellyfin.Called("POST /Packages/Installed/HomePort%20SSO"));
    }

    [Theory]
    [InlineData("10.8.13", "Jellyfin 10.8.13 is too old for HomePort SSO: its releases are built for Jellyfin 10.11 and newer. Update Jellyfin first.")]
    [InlineData("12.4.0", "Jellyfin found no release of HomePort SSO it can install. Check the plugin repository address and that Jellyfin can download it.")]
    public async Task Installing_when_jellyfin_finds_no_release_for_itself_says_why(string version, string message)
    {
        await _app.ResetAsync();
        HealthyInstall();
        // As Jellyfin 10.8.13 answers when the manifest has no release for its version (HomePort SSO targets 10.11).
        _app.Jellyfin.On("POST /Packages/Installed/HomePort%20SSO", _ => FakeApp.Json(
            """{"type":"https://tools.ietf.org/html/rfc7231#section-6.5.4","title":"Not Found","status":404}""", HttpStatusCode.NotFound));
        _app.Jellyfin.On("GET /System/Info", _ => FakeApp.Json($$"""{"ServerName":"media","Version":"{{version}}","Id":"server-1","HasPendingRestart":false}"""));
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync($"no-release-coadmin-{version.Replace('.', '-')}", groupId: GroupLevels.CoAdmin));

        using var response = await coAdmin.PostAsync(new Uri(PluginPath, UriKind.Relative), null, Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(message, (await EnvelopeAsync(response)).GetProperty("message").GetString());
        Assert.False(_app.Jellyfin.Called("POST /System/Restart"));
    }

    [Fact]
    public async Task The_test_says_single_sign_on_cant_use_quick_connect_on_jellyfin_10_8()
    {
        await _app.ResetAsync();
        _app.Jellyfin.On("GET /System/Info/Public", _ => FakeApp.Json("""{"ServerName":"media","Version":"10.8.13","ProductName":"Jellyfin Server","Id":"server-1"}"""));
        _app.Jellyfin.On("GET /QuickConnect/Enabled", _ => FakeApp.Json("true"));

        var checks = await _app.WithScopeAsync(services => JellyfinConnectionTest.RunAsync(services, Ct));

        Assert.Contains(new SsoCheck(true, "Quick Connect is on."), checks);
        Assert.False(Assert.Single(checks, check => check.Text.StartsWith("Jellyfin 10.8.13 can't approve Quick Connect", StringComparison.Ordinal)).Ok);
        Assert.Contains(new SsoCheck(true, "The API key works."), checks);

        _app.Jellyfin.On("GET /System/Info/Public", _ => FakeApp.Json("""{"ServerName":"media","Version":"10.9.0","Id":"server-1"}"""));
        Assert.DoesNotContain(await _app.WithScopeAsync(services => JellyfinConnectionTest.RunAsync(services, Ct)), check => !check.Ok);
    }

    [Fact]
    public async Task Installing_from_another_site_is_refused()
    {
        await _app.ResetAsync();
        HealthyInstall();
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync("csrf-coadmin", groupId: GroupLevels.CoAdmin));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(PluginPath, UriKind.Relative));
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await coAdmin.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_app.Jellyfin.Requests);
    }

    [Fact]
    public async Task Where_passwords_go_changes_only_once_the_admin_confirmed_its_them()
    {
        await _app.ResetAsync();
        var admin = await _app.CallerAsync(await _app.AddUserAsync("confirm-signon", groupId: GroupLevels.Admin));
        var jellyfin = new JellyfinSsoSettings { Enabled = true, Url = "https://media.example.test" };
        var seerr = new SeerrSsoSettings { Enabled = true, Url = "https://requests.example.test" };

        Assert.Equal(HomePort.Web.Auth.Oidc.SignInProof.NothingYet, await SsoAdmin.SaveJellyfinAsync(Scopes, admin, jellyfin, "typed-key", new Confirmation(null), Ct));
        Assert.Equal(HomePort.Web.Auth.Oidc.SignInProof.NothingYet, await SsoAdmin.SaveSeerrAsync(Scopes, admin, seerr, "typed-key", "typed-password", new Confirmation(null), Ct));
        Assert.Equal(SsoFixture.JellyfinUrl, (await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section)).Url);
        Assert.NotEqual(seerr.Url, (await ReadAsync<SeerrSsoSettings>(SeerrSsoSettings.Section)).Url);

        // Both cards are saved with the page's one confirmation.
        var confirmation = Confirmed.Settings(Scopes, admin);
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, jellyfin, "typed-key", confirmation, Ct));
        Assert.Null(await SsoAdmin.SaveSeerrAsync(Scopes, admin, seerr, "typed-key", "typed-password", confirmation, Ct));
        Assert.Equal(jellyfin.Url, (await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section)).Url);
        Assert.Equal(seerr.Url, (await ReadAsync<SeerrSsoSettings>(SeerrSsoSettings.Section)).Url);
    }

    [Fact]
    public async Task Only_admins_save_the_settings_and_secrets_stay_write_only()
    {
        await _app.ResetAsync();
        var coAdmin = await _app.CallerAsync(await _app.AddUserAsync("save-coadmin", groupId: GroupLevels.CoAdmin));
        var admin = await _app.CallerAsync(await _app.AddUserAsync("save-admin", groupId: GroupLevels.Admin));
        var submitted = new JellyfinSsoSettings { Enabled = true, Url = "https://elsewhere.example" };

        Assert.Equal(SsoAdmin.AdminOnly, await SsoAdmin.SaveJellyfinAsync(Scopes, coAdmin, submitted, "stolen-key", Confirmed.Settings(Scopes, coAdmin), Ct));
        Assert.Equal(SsoFixture.JellyfinUrl, (await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section)).Url);
        Assert.Equal(SsoFixture.ApiKey, await SecretAsync(JellyfinSsoSettings.ApiKeySecret));

        Assert.NotNull(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { Url = "ftp://jellyfin" }, null, Confirmed.Settings(Scopes, admin), Ct));
        Assert.NotNull(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { PluginRepository = "http://plain.example/manifest.json" }, null, Confirmed.Settings(Scopes, admin), Ct));
        Assert.NotNull(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { CookieMinutes = -1 }, null, Confirmed.Settings(Scopes, admin), Ct));
        Assert.NotNull(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { CookieMinutes = JellyfinSsoSettings.MaxCookieMinutes + 1 }, null, Confirmed.Settings(Scopes, admin), Ct));

        // A masked key stays while the address does.
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { Url = SsoFixture.JellyfinUrl }, SecretStore.Masked, Confirmed.Settings(Scopes, admin), Ct));
        Assert.Equal(SsoFixture.ApiKey, await SecretAsync(JellyfinSsoSettings.ApiKeySecret));
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, submitted, "typed-key", Confirmed.Settings(Scopes, admin), Ct));
        Assert.Equal("https://elsewhere.example", (await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section)).Url);
        Assert.Equal("typed-key", await SecretAsync(JellyfinSsoSettings.ApiKeySecret));

        Assert.Null(await SsoAdmin.SaveSeerrAsync(Scopes, admin, new SeerrSsoSettings { Url = SsoFixture.SeerrUrl, FallbackUser = "requests@example.test" }, "seerr-key", "fallback-password", Confirmed.Settings(Scopes, admin), Ct));
        Assert.Equal("fallback-password", await SecretAsync(SeerrSsoSettings.FallbackPasswordSecret));
        Assert.Null(await SsoAdmin.SaveSeerrAsync(Scopes, admin, new SeerrSsoSettings { Url = SsoFixture.SeerrUrl }, SecretStore.Masked, string.Empty, Confirmed.Settings(Scopes, admin), Ct));
        Assert.Equal("seerr-key", await SecretAsync(SeerrSsoSettings.ApiKeySecret));
        Assert.Null(await SecretAsync(SeerrSsoSettings.FallbackPasswordSecret));
    }

    [Theory]
    [InlineData("/admin/sso/apps", "Jellyfin API URL")]
    [InlineData("/admin/sso/apps", "Seerr URL")]
    public async Task The_pages_render_for_co_admins_and_are_in_the_menu(string path, string text)
    {
        await _app.ResetAsync();
        using var coAdmin = await _app.SignedInBrowserAsync(await _app.AddUserAsync($"page-coadmin-{text.Replace(' ', '-')}", groupId: GroupLevels.CoAdmin));
        using var user = await _app.SignedInBrowserAsync(await _app.AddUserAsync($"page-user-{text.Replace(' ', '-')}"));

        using var allowed = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Ct);
        using var denied = await user.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains(text, await allowed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(HomePort.Web.Components.Admin.AdminNav.Items, item => item.Href == path);
    }

    [Theory]
    [InlineData("example.test", true, false, IntegrationTls.CustomCa)]
    [InlineData("example.test", false, false, IntegrationTls.Verify)]
    [InlineData("example.test", false, true, IntegrationTls.Skip)]
    // Passwords go here, so an IP address is checked too unless the admin says otherwise (the shared default skips it).
    [InlineData("192.168.1.10", false, false, IntegrationTls.Verify)]
    [InlineData("192.168.1.10", true, false, IntegrationTls.CustomCa)]
    [InlineData("192.168.1.10", false, true, IntegrationTls.Skip)]
    [InlineData("[fd00::10]", false, false, IntegrationTls.Verify)]
    public async Task Sso_clients_check_certificates_unless_the_admin_turned_the_check_off(string host, bool useCustomCertificate, bool disableCertCheck, IntegrationTls expected)
    {
        var apps = Enum.GetValues<IntegrationTls>().ToDictionary(tls => tls, _ => (Jellyfin: new FakeApp(), Seerr: new FakeApp()));
        foreach (var (jellyfin, seerr) in apps.Values)
        {
            jellyfin.On("GET /System/Info/Public", _ => FakeApp.Json("""{"ServerName":"Media","Version":"10.11.0"}"""));
            seerr.On("GET /api/v1/status", _ => FakeApp.Json("""{"version":"2.7.0"}"""));
        }

        using var factory = new HomePortFactory
        {
            ConfigureServices = services =>
            {
                foreach (var (tls, app) in apps)
                {
                    SsoFixture.Route(services, SsoHttp.Jellyfin, tls, app.Jellyfin);
                    SsoFixture.Route(services, SsoHttp.Seerr, tls, app.Seerr);
                }
            },
        };
        WriteCustomCa(factory.DataPath);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(JellyfinSsoSettings.Section, new JellyfinSsoSettings { Url = $"https://{host}:8920", UseCustomCertificate = useCustomCertificate, DisableCertCheck = disableCertCheck }, Ct);
        await store.SaveAsync(SeerrSsoSettings.Section, new SeerrSsoSettings { Url = $"https://{host}:5055", UseCustomCertificate = useCustomCertificate, DisableCertCheck = disableCertCheck }, Ct);

        await JellyfinConnectionTest.RunAsync(scope.ServiceProvider, Ct);
        await SeerrConnectionTest.RunAsync(scope.ServiceProvider, Ct);

        foreach (var (tls, app) in apps)
        {
            Assert.Equal(tls == expected, app.Jellyfin.Called("GET /System/Info/Public"));
            Assert.Equal(tls == expected, app.Seerr.Called("GET /api/v1/status"));
        }
    }

    [Theory]
    [InlineData("https://192.168.1.10:8920", false, true)]
    [InlineData("https://192.168.1.10:8920", true, false)]
    [InlineData("https://jellyfin.example.test", false, false)]
    public async Task The_jellyfin_page_explains_certificate_checks_for_an_ip_address(string url, bool disableCertCheck, bool hint)
    {
        await _app.ResetAsync();
        await _app.SaveAsync(new JellyfinSsoSettings { Url = url, DisableCertCheck = disableCertCheck });
        using var admin = await _app.SignedInBrowserAsync(await _app.AddUserAsync($"hint-admin-{url.Length}-{disableCertCheck}", groupId: GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri("/admin/sso/apps", UriKind.Relative), Ct);

        Assert.Equal(hint, html.Contains("the certificate must name", StringComparison.Ordinal));
    }

    // A synthetic CA where the homepage settings page stores the uploaded one.
    private static void WriteCustomCa(string dataPath)
    {
        using var key = System.Security.Cryptography.ECDsa.Create();
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=HomePort test CA", key, System.Security.Cryptography.HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(dataPath, "certs", "custom-ca.pem");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, certificate.ExportCertificatePem());
    }

    private Task<T> ReadAsync<T>(string section)
        where T : class, new() =>
        _app.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetAsync<T>(section, Ct));

    private Task<string?> SecretAsync(string name) =>
        _app.WithScopeAsync(services => services.GetRequiredService<SecretStore>().GetAsync(name, Ct));
}
