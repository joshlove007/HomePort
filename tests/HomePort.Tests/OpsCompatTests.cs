using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Data;
using HomePort.Tests.Avatars;
using HomePort.Tests.SelfService;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Mail;
using HomePort.Web.Users.Avatars;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>One app for the ops compat tests; its ping may reach loopback, so a local listener can stand in for a LAN host.</summary>
public sealed class OpsCompatFixture : IDisposable
{
    public HomePortFactory Factory { get; } = new()
    {
        TestServices = services => services.AddSingleton(new HostPing { AllowAddress = IPAddress.IsLoopback }),
    };

    public void Dispose() => Factory.Dispose();
}

public sealed class OpsCompatTests(OpsCompatFixture fixture) : IClassFixture<OpsCompatFixture>
{
    private HomePortFactory Factory => fixture.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<HttpClient> ClientAsync(int groupId) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(CompatCalls.Unique("ops"), groupId));

    private static HttpRequestMessage Upload(string path, byte[] bytes, string fileName) =>
        new(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", fileName } },
        };

    [Fact]
    public async Task Co_admins_upload_list_find_and_delete_tab_images()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var user = await ClientAsync(GroupLevels.User);

        var denied = await CompatCalls.SendAsync(user, Upload("/api/v2/image", TestImages.Png, "x.png"));
        var notImage = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/image", Encoding.ASCII.GetBytes("<svg onload=alert(1)>"), "x.png"));
        var cutOff = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/image", TestImages.Png[..^12], "x.png"));
        var uploaded = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/image", TestImages.Png, "../../evil.png"));

        denied.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        notImage.AssertError(HttpStatusCode.UnprocessableEntity, "Upload a PNG, JPEG, GIF, WebP or ICO image");
        cutOff.AssertError(HttpStatusCode.UnprocessableEntity, "Upload a PNG, JPEG, GIF, WebP or ICO image");
        uploaded.AssertSuccess("Image uploaded");
        var name = uploaded.Data.GetProperty("name").GetString()!;
        Assert.Matches("^[0-9a-f]{32}\\.png$", name);
        Assert.Equal("images/tabs/" + name, uploaded.Data.GetProperty("image").GetString());
        Assert.Equal("/images/tabs/" + name, uploaded.Data.GetProperty("url").GetString());
        Assert.True(File.Exists(Path.Combine(Factory.DataPath, "images", "tabs", name)));
        Assert.Single(await Factory.AuditAsync("tab.image.upload"), entry => entry.Detail == $"Image {name}");

        var list = await CompatCalls.GetAsync(coAdmin, "/api/v2/image");
        list.AssertSuccess(null);
        Assert.Contains(list.Data.EnumerateArray(), row => row.GetProperty("name").GetString() == name && row.GetProperty("type").GetString() == "upload");
        var plex = Assert.Single(list.Data.EnumerateArray(), row => row.GetProperty("name").GetString() == "plex");
        Assert.Equal("dashboard-icons::plex", plex.GetProperty("image").GetString());
        Assert.DoesNotContain(Factory.DataPath, list.Data.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var page = await CompatCalls.GetAsync(coAdmin, "/api/v2/image/select?search=sonarr&limit=2&page=1");
        page.AssertSuccess(null);
        Assert.Equal(2, page.Data.GetProperty("results").GetArrayLength());
        Assert.All(page.Data.GetProperty("results").EnumerateArray(), row => Assert.Contains("sonarr", row.GetProperty("name").GetString(), StringComparison.Ordinal));
        Assert.Equal(page.Data.GetProperty("total").GetInt32() > 2, page.Data.GetProperty("more").GetBoolean());

        (await CompatCalls.DeleteAsync(user, "/api/v2/image/" + name)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.DeleteAsync(coAdmin, "/api/v2/image/" + name)).AssertSuccess(null, HttpStatusCode.NoContent);
        (await CompatCalls.DeleteAsync(coAdmin, "/api/v2/image/" + name)).AssertError(HttpStatusCode.NotFound, "Image not found");
        (await CompatCalls.DeleteAsync(coAdmin, "/api/v2/image/..%2F" + DatabaseSetup.DatabaseFileName)).AssertError(HttpStatusCode.NotFound, "Image not found");
        Assert.False(File.Exists(Path.Combine(Factory.DataPath, "images", "tabs", name)));
        Assert.True(File.Exists(Factory.DatabasePath));
    }

    [Fact]
    public async Task Icon_catalogue_lists_the_bundled_font_sets_for_co_admins()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var guest = Factory.AnonymousClient();

        var all = await CompatCalls.GetAsync(coAdmin, "/api/v2/icon");
        var search = await CompatCalls.GetAsync(coAdmin, "/api/v2/icon?search=cog&set=fontawesome");

        all.AssertSuccess(null);
        Assert.Equal(IconFonts.Sets.Select(s => s.Name), all.Data.EnumerateArray().Select(s => s.GetProperty("set").GetString()));
        var weather = all.Data.EnumerateArray().Single(s => s.GetProperty("set").GetString() == "weathericon").GetProperty("icons");
        Assert.Contains(weather.EnumerateArray(), icon => icon.GetString() == "weathericon::day-sunny");
        var fontAwesome = Assert.Single(search.Data.EnumerateArray());
        Assert.Contains(fontAwesome.GetProperty("icons").EnumerateArray(), icon => icon.GetString() == "fontawesome::gear");
        (await CompatCalls.GetAsync(guest, "/api/v2/icon")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Admins_create_list_and_delete_database_backups_but_download_them_on_the_page()
    {
        using var admin = await ClientAsync(GroupLevels.Admin);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);

        (await CompatCalls.GetAsync(coAdmin, "/api/v2/backup")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/backup", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using (var crossSite = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/backup", UriKind.Relative)))
        {
            crossSite.Headers.Add("Origin", "https://evil.example");
            (await CompatCalls.SendAsync(admin, crossSite)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/backup");
        }

        var created = await CompatCalls.PostAsync(admin, "/api/v2/backup", new { });
        created.AssertSuccess("Backup created");
        var name = created.Data.GetProperty("name").GetString()!;
        Assert.Matches("^homeport-[0-9]{14}(-[0-9]+)?\\.db$", name);
        Assert.True(File.Exists(Path.Combine(Factory.DataPath, "backups", name)));

        var list = await CompatCalls.GetAsync(admin, "/api/v2/backup");
        Assert.Contains(list.Data.EnumerateArray(), row => row.GetProperty("name").GetString() == name && row.GetProperty("size").GetInt64() > 0);
        Assert.DoesNotContain(Factory.DataPath.Replace("\\", "\\\\", StringComparison.Ordinal), list.Data.GetRawText(), StringComparison.OrdinalIgnoreCase);

        const string OnThePage = "Backups can't be downloaded here. An Admin downloads them on HomePort's Backup & restore page.";
        (await CompatCalls.GetAsync(admin, "/api/v2/backup/" + name)).AssertError(HttpStatusCode.Forbidden, OnThePage);
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/backup/" + name)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        string key;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            key = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
        }

        using (var scripted = Factory.AnonymousClient())
        {
            scripted.DefaultRequestHeaders.Add("Token", key);
            (await CompatCalls.GetAsync(scripted, "/api/v2/backup")).AssertSuccess(null);
            (await CompatCalls.GetAsync(scripted, "/api/v2/backup/" + name)).AssertError(HttpStatusCode.Forbidden, OnThePage);
        }

        (await CompatCalls.DeleteAsync(admin, "/api/v2/backup/..%2F" + DatabaseSetup.DatabaseFileName)).AssertError(HttpStatusCode.NotFound, "Backup not found");
        (await CompatCalls.DeleteAsync(coAdmin, "/api/v2/backup/" + name)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.DeleteAsync(admin, "/api/v2/backup/" + name)).AssertSuccess(null, HttpStatusCode.NoContent);
        Assert.False(File.Exists(Path.Combine(Factory.DataPath, "backups", name)));
        Assert.Single(await Factory.AuditAsync("database.backup"), entry => entry.Detail == $"Backup {name}");
        Assert.Empty(await Factory.AuditAsync("database.backup.download"));
        Assert.Single(await Factory.AuditAsync("database.backup.delete"));
    }

    [Fact]
    public async Task Admins_switch_the_journal_mode_between_wal_and_delete()
    {
        using var admin = await ClientAsync(GroupLevels.Admin);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);

        var before = await CompatCalls.GetAsync(admin, "/api/v2/database/journal");
        before.AssertSuccess(null);
        var original = before.Data.GetString()!;
        Assert.Contains(original, DatabaseJournal.Modes);
        var other = original == "WAL" ? "DELETE" : "WAL";

        (await CompatCalls.GetAsync(coAdmin, "/api/v2/database/journal")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/database/journal/" + other, new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PutAsync(admin, "/api/v2/database/journal/MEMORY", new { }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "option is invalid, use WAL or DELETE");

        await SetJournalAsync(admin, other.ToLowerInvariant());
        Assert.Equal(other, (await CompatCalls.GetAsync(admin, "/api/v2/database/journal")).Data.GetString());
        await SetJournalAsync(admin, original);
        Assert.Equal(original, (await CompatCalls.GetAsync(admin, "/api/v2/database/journal")).Data.GetString());
        Assert.Equal(2, (await Factory.AuditAsync("database.journal")).Count);
    }

    // Leaving WAL needs the database to itself; a background job can hold it for a moment, which the route reports.
    private static async Task SetJournalAsync(HttpClient admin, string mode)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await CompatCalls.PutAsync(admin, "/api/v2/database/journal/" + mode, new { });
            if (result.Status == HttpStatusCode.OK || attempt == 4)
            {
                result.AssertSuccess($"Journal mode is {mode.ToUpperInvariant()}");
                return;
            }

            Assert.Equal(HttpStatusCode.Conflict, result.Status);
            await Task.Delay(200, Cancel);
        }
    }

    [Fact]
    public async Task Log_routes_answer_that_there_are_no_log_files()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var user = await ClientAsync(GroupLevels.User);

        var read = await CompatCalls.GetAsync(coAdmin, "/api/v2/log/1/abc");
        var purge = await CompatCalls.DeleteAsync(coAdmin, "/api/v2/log");

        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.Equal(0, read.Data.GetArrayLength());
        Assert.Equal("success", purge.Result);
        (await CompatCalls.GetAsync(user, "/api/v2/log")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Co_admins_upload_the_custom_ca_and_keys_are_refused()
    {
        var deputy = await Factory.AddUserAsync(CompatCalls.Unique("ops"), GroupLevels.CoAdmin);
        using var coAdmin = await Factory.SignedInClientAsync(deputy);
        using var user = await ClientAsync(GroupLevels.User);
        var session = await Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == deputy.Id).Select(s => s.Id).SingleAsync(Cancel));
        void Confirm() => Confirmed.Again(Factory.Services, new HomePort.Web.Auth.CurrentUser(deputy.Id, deputy.Username, deputy.GroupId, session));
        using var key = ECDsa.Create();
        using var ca = new CertificateRequest("CN=Ops Test CA", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = HomepageSetup.CustomCaPath(Factory.Services.GetRequiredService<HomePortOptions>());
        var withKey = Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());

        (await CompatCalls.SendAsync(user, Upload("/api/v2/certificate/custom", ca.Export(X509ContentType.Cert), "ca.crt")))
            .AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Equal(HttpStatusCode.Forbidden, (await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/certificate/custom", ca.Export(X509ContentType.Cert), "ca.crt"))).Status);
        Confirm();
        var refused = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/certificate/custom", withKey, "ca.pem"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.False(File.Exists(path));

        Confirm();
        (await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/certificate/custom", ca.Export(X509ContentType.Cert), "ca.crt")))
            .AssertSuccess("Custom certificate uploaded");
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await File.ReadAllTextAsync(path, Cancel), StringComparison.Ordinal);
        Assert.Single(await Factory.AuditAsync("homepage.customca"));
        File.Delete(path);
    }

    [Fact]
    public async Task Admins_ping_a_few_hosts_and_get_milliseconds_or_false()
    {
        using var admin = await ClientAsync(GroupLevels.Admin);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var closed = ClosedLoopbackAddress();

        var result = await CompatCalls.PostAsync(admin, "/api/v2/ping", new { list = new[] { open, closed, "not a host/path" } });
        var one = await CompatCalls.GetAsync(admin, "/api/v2/ping/" + Uri.EscapeDataString(open));

        result.AssertSuccess(null);
        Assert.True(result.Data.GetProperty(open).GetInt64() >= 0);
        Assert.False(result.Data.GetProperty(closed).GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, result.Data.GetProperty("not a host/path").ValueKind);
        Assert.True(one.Data.GetInt64() >= 0);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/ping", new { list = open })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(admin, "/api/v2/ping", new { list = Enumerable.Range(1, 11).Select(i => $"host{i}.test").ToArray() }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "list is over limit of: 10");
        (await CompatCalls.PostAsync(admin, "/api/v2/ping", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "list was not supplied");
    }

    private static string ClosedLoopbackAddress()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return $"127.0.0.1:{port}";
    }

    [Fact]
    public async Task The_default_ping_never_contacts_loopback_link_local_or_metadata_addresses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Assert.Null(await HostPing.Default.PingAsync($"127.0.0.1:{port}", Cancel));
        Assert.Null(await HostPing.Default.PingAsync($"http://localhost:{port}/", Cancel));
        Assert.Null(await HostPing.Default.PingAsync("169.254.169.254", Cancel));
        Assert.Null(await HostPing.Default.PingAsync("[fe80::1]:80", Cancel));
        Assert.Null(await HostPing.Default.PingAsync("user:pass@example.test", Cancel));
        Assert.Equal(("10.0.0.5", 8080), HostPing.Parse("10.0.0.5:8080"));
        Assert.Equal(("nas.lan", 443), HostPing.Parse("https://nas.lan/path?q=1"));
        Assert.Equal(("fd00::5", 80), HostPing.Parse("fd00::5"));
        Assert.Equal(("fd00::5", 81), HostPing.Parse("[fd00::5]:81"));
        Assert.Null(HostPing.Parse("ftp://nas.lan"));
    }

    [Fact]
    public async Task Unsupported_routes_answer_501_after_the_level_check()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var guest = Factory.AnonymousClient();

        var update = await CompatCalls.GetAsync(coAdmin, "/api/v2/update/docker");
        var marketplace = await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/marketplace");
        var form = await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/main");
        var wizard = await CompatCalls.PostAsync(guest, "/api/v2/wizard", new { });
        var sponsors = await CompatCalls.GetAsync(guest, "/api/v2/sponsors/all");
        var page = await CompatCalls.GetAsync(guest, "/api/v2/organizr/settings/a/b");

        update.AssertError(HttpStatusCode.NotImplemented, "Self-update is not supported in HomePort: update the container image instead");
        Assert.Equal(HttpStatusCode.NotImplemented, marketplace.Status);
        Assert.Equal(HttpStatusCode.NotImplemented, form.Status);
        Assert.Equal(HttpStatusCode.NotImplemented, wizard.Status);
        Assert.Equal(HttpStatusCode.NotImplemented, sponsors.Status);
        Assert.Equal(HttpStatusCode.NotImplemented, page.Status);
        (await CompatCalls.GetAsync(guest, "/api/v2/update")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.GetAsync(guest, "/api/v2/themes/marketplace")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        var news = await CompatCalls.GetAsync(coAdmin, "/api/v2/news");
        var themes = await CompatCalls.GetAsync(coAdmin, "/api/v2/themes");
        Assert.Equal(0, news.Data.GetArrayLength());
        Assert.Equal(0, themes.Data.GetArrayLength());
        (await CompatCalls.GetAsync(guest, "/api/v2/news")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Homepage_item_debug_shows_that_items_config_keys_with_secrets_masked()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var user = await ClientAsync(GroupLevels.User);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("homepage.plex.token", "synthetic-plex-token-123", Cancel);
        }

        var debug = await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/homepage/plex/debug");

        debug.AssertSuccess("Settings of plex");
        var keys = debug.Data.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("plexToken", keys);
        Assert.Contains("homepagePlexEnabled", keys);
        Assert.Contains("homepageOrderplexrecent", keys);
        // In the plex section without the item's name in front.
        Assert.Contains("cacheImageSize", keys);
        Assert.DoesNotContain("jellyfinURL", keys);
        Assert.DoesNotContain("synthetic-plex-token-123", debug.Data.GetRawText(), StringComparison.Ordinal);
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/homepage/nosuchitem/debug")).AssertError(HttpStatusCode.NotFound, "Homepage item not found");
        (await CompatCalls.GetAsync(user, "/api/v2/settings/homepage/plex/debug")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Homepage_item_debug_is_only_for_homepage_items_and_shows_their_whole_section()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("homepage.trakt.clientSecret", "synthetic-trakt-secret-456", Cancel);
        }

        var trakt = await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/homepage/Trakt/debug");

        trakt.AssertSuccess("Settings of Trakt");
        var keys = trakt.Data.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("calendarStartTrakt", keys);
        Assert.Contains("calendarEndTrakt", keys);
        Assert.Contains("traktClientSecret", keys);
        Assert.Contains("homepageTraktEnabled", keys);
        Assert.DoesNotContain("synthetic-trakt-secret-456", trakt.Data.GetRawText(), StringComparison.Ordinal);
        // Config keys start with these names, but they aren't homepage items.
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/homepage/sso/debug")).AssertError(HttpStatusCode.NotFound, "Homepage item not found");
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/settings/homepage/ldap/debug")).AssertError(HttpStatusCode.NotFound, "Homepage item not found");
    }

    [Theory]
    [InlineData("sonarrqueue", "sonarr")]
    [InlineData("radarrqueue", "radarr")]
    public async Task Queue_widget_debug_shows_the_settings_they_share_with_their_app(string item, string app)
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        var secret = $"synthetic-{app}-key-789";
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync($"homepage.{app}.token", secret, Cancel);
        }

        var debug = await CompatCalls.GetAsync(coAdmin, $"/api/v2/settings/homepage/{item}/debug");

        debug.AssertSuccess($"Settings of {item}");
        var keys = debug.Data.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains(app + "URL", keys);
        Assert.Contains(app + "Token", keys);
        Assert.DoesNotContain(secret, debug.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Php_mailer_routes_use_the_email_settings_for_admins_only()
    {
        using var admin = await ClientAsync(GroupLevels.Admin);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        await Factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(MailSettings.Section,
                new MailSettings { Host = "smtp.example.test", Port = 465, Security = MailSettings.SecurityTls, Username = "mailer", FromAddress = "homeport@example.test" }, Cancel);
            db.Users.Add(new User { Username = CompatCalls.Unique("mailed"), Email = "mailed@example.test", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(MailSettings.PasswordSecret, "synthetic-mail-password", Cancel);
        }

        var settings = await CompatCalls.GetAsync(admin, "/api/v2/plugins/php-mailer/settings");
        var list = await CompatCalls.GetAsync(admin, "/api/v2/plugins/php-mailer/email/list");
        var test = await CompatCalls.GetAsync(admin, "/api/v2/plugins/php-mailer/email/test");
        var send = await CompatCalls.PostAsync(admin, "/api/v2/plugins/php-mailer/email/send", new { subject = "x", body = "y" });

        settings.AssertSuccess(null);
        var options = settings.Data.GetProperty("Options").EnumerateArray().ToDictionary(o => o.GetProperty("name").GetString()!, o => o.GetProperty("value"));
        Assert.Equal("smtp.example.test", options["PHPMAILER-smtpHost"].GetString());
        Assert.Equal("ssl", options["PHPMAILER-smtpHostType"].GetString());
        Assert.Equal("***Secure***", options["PHPMAILER-smtpHostPassword"].GetString());
        Assert.DoesNotContain("synthetic-mail-password", settings.Data.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(list.Data.EnumerateArray(), row => row.GetProperty("email").GetString() == "mailed@example.test");
        // The test email goes to the caller's own address, and this admin has none.
        test.AssertError(HttpStatusCode.UnprocessableEntity, "email was not supplied");
        Assert.Equal(HttpStatusCode.NotImplemented, send.Status);
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/php-mailer/settings")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/php-mailer/email/list")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Backups_started_together_get_their_own_names_and_a_failed_one_leaves_nothing()
    {
        var clock = new FixedTime(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var folder = DatabaseBackups.Folder(db);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".incomplete-planted.tmp"), "half a backup", Cancel);

        var made = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => DatabaseBackups.CreateAsync(db, clock, Cancel)));

        // Every backup keeps its own file: the six free names of that second, nothing replaced (on Linux a plain
        // no-overwrite move could hand two backups the same name and keep only one copy).
        string[] expected = ["homeport-20300102030405.db", .. Enumerable.Range(2, 5).Select(n => $"homeport-20300102030405-{n}.db")];
        Assert.Equal(expected.Order(StringComparer.Ordinal), made.Select(b => b.Name).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), DatabaseBackups.List(db).Select(b => b.Name).Where(n => n.StartsWith("homeport-2030", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(made, b => Assert.True(new FileInfo(Path.Combine(folder, b.Name)).Length > 0));
        Assert.Equal([Path.Combine(folder, ".incomplete-planted.tmp")], Directory.EnumerateFiles(folder, ".incomplete-*"));
        Assert.DoesNotContain(DatabaseBackups.List(db), b => b.Name.StartsWith('.'));
        Assert.Null(DatabaseBackups.Find(db, ".incomplete-planted.tmp"));
        foreach (var backup in made)
        {
            File.Delete(Path.Combine(folder, backup.Name));
        }

        File.Delete(Path.Combine(folder, ".incomplete-planted.tmp"));

        // The source can't be opened, so the copy fails: no backup and no temporary file stays behind.
        using var temp = new TempDirectory();
        await using var missing = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>()
            .UseSqlite($"Data Source={Path.Combine(temp.Path, "missing.db")};Pooling=False").Options);
        await Assert.ThrowsAsync<SqliteException>(() => DatabaseBackups.CreateAsync(missing, clock, Cancel));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(temp.Path, DatabaseSetup.BackupFolderName)));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Ico_uploads_need_a_sound_directory_and_a_real_png_or_bitmap_inside()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        var dib = Dib();
        byte[] garbage = [.. Enumerable.Repeat((byte)0x41, 64)];

        Assert.True(ImageCheck.IsWellFormed(Ico(TestImages.Png), ".ico"));
        Assert.True(ImageCheck.IsWellFormed(Ico(dib), ".ico"));
        Assert.False(ImageCheck.IsWellFormed([0, 0, 1, 0], ".ico"));
        Assert.False(ImageCheck.IsWellFormed([0, 0, 1, 0, 0, 0], ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(TestImages.Png, offset: 4000), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(TestImages.Png, offset: 2), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(garbage), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(TestImages.Png[..^12]), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(dib[..^20]), ".ico"));

        // Entries may not overlap (each byte is checked once) and an icon holds at most 256 images.
        Assert.False(ImageCheck.IsWellFormed(IcoSharing(TestImages.Png, entries: 2), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(IcoSharing(TestImages.Png, entries: 257), ".ico"));
        Assert.True(ImageCheck.IsWellFormed(IcoOf(TestImages.Png, dib), ".ico"));

        var good = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/image", Ico(TestImages.Png), "favicon.ico"));
        var signatureOnly = await CompatCalls.SendAsync(coAdmin, Upload("/api/v2/image", [0, 0, 1, 0, 1, 0, .. garbage], "favicon.ico"));

        good.AssertSuccess("Image uploaded");
        Assert.EndsWith(".ico", good.Data.GetProperty("name").GetString(), StringComparison.Ordinal);
        signatureOnly.AssertError(HttpStatusCode.UnprocessableEntity, "Upload a PNG, JPEG, GIF, WebP or ICO image");
    }

    /// <summary>An icon file whose <paramref name="entries"/> directory entries all point at the same <paramref name="payload"/>.</summary>
    private static byte[] IcoSharing(byte[] payload, int entries)
    {
        var start = 6 + (16 * entries);
        var ico = new byte[start + payload.Length];
        ico[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), (ushort)entries);
        for (var i = 0; i < entries; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(6 + (16 * i) + 8), (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(6 + (16 * i) + 12), (uint)start);
        }

        payload.CopyTo(ico, start);
        return ico;
    }

    /// <summary>An icon file with one entry per payload, stored one after another.</summary>
    private static byte[] IcoOf(params byte[][] payloads)
    {
        var start = 6 + (16 * payloads.Length);
        var ico = new byte[start + payloads.Sum(p => p.Length)];
        ico[2] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), (ushort)payloads.Length);
        var offset = start;
        for (var i = 0; i < payloads.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(6 + (16 * i) + 8), (uint)payloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(6 + (16 * i) + 12), (uint)offset);
            payloads[i].CopyTo(ico, offset);
            offset += payloads[i].Length;
        }

        return ico;
    }

    /// <summary>A one-image icon file holding <paramref name="payload"/> at <paramref name="offset"/> (22, right after the directory, by default).</summary>
    private static byte[] Ico(byte[] payload, uint offset = 22)
    {
        var ico = new byte[22 + payload.Length];
        ico[2] = 1;
        ico[4] = 1;
        ico[6] = 2;
        ico[7] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(14), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18), offset);
        payload.CopyTo(ico, 22);
        return ico;
    }

    /// <summary>A 2×2, 32-bit icon bitmap: header (height doubled for the mask), pixel rows, then the mask rows.</summary>
    private static byte[] Dib() => Dib(bits: 32, compression: 0, extra: 16 + 8);

    /// <summary>A 2×2 icon bitmap header with room for <paramref name="extra"/> bytes past it (zeros).</summary>
    private static byte[] Dib(ushort bits, uint compression, int extra)
    {
        var dib = new byte[40 + extra];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), bits);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), compression);
        return dib;
    }

    [Fact]
    public void Icon_bitmaps_need_their_mask_rows_below_32_bits_and_their_color_masks_with_bitfields()
    {
        // 24 bits, 2×2: two 8-byte pixel rows, then two 4-byte mask rows.
        Assert.True(ImageCheck.IsWellFormed(Ico(Dib(bits: 24, compression: 0, extra: 16 + 8)), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(Dib(bits: 24, compression: 0, extra: 16)), ".ico"));
        // 8 bits: a 256-color palette, two 4-byte pixel rows, then the mask.
        Assert.True(ImageCheck.IsWellFormed(Ico(Dib(bits: 8, compression: 0, extra: 1024 + 8 + 8)), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(Dib(bits: 8, compression: 0, extra: 1024 + 8)), ".ico"));
        // 32 bits: the mask may be left out.
        Assert.True(ImageCheck.IsWellFormed(Ico(Dib(bits: 32, compression: 0, extra: 16)), ".ico"));
        // BI_BITFIELDS after a 40-byte header: 12 bytes of red, green and blue masks before the pixels.
        Assert.True(ImageCheck.IsWellFormed(Ico(Dib(bits: 32, compression: 3, extra: 12 + 16)), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(Dib(bits: 32, compression: 3, extra: 16)), ".ico"));
        Assert.True(ImageCheck.IsWellFormed(Ico(Dib(bits: 16, compression: 3, extra: 12 + 8 + 8)), ".ico"));
        Assert.False(ImageCheck.IsWellFormed(Ico(Dib(bits: 16, compression: 3, extra: 8 + 8)), ".ico"));
    }

    [Fact]
    public async Task Leaving_wal_while_another_connection_reads_answers_409_not_500()
    {
        using var admin = await ClientAsync(GroupLevels.Admin);
        var original = (await CompatCalls.GetAsync(admin, "/api/v2/database/journal")).Data.GetString()!;
        await SetJournalAsync(admin, "WAL");

        await using (var reader = new SqliteConnection($"Data Source={Factory.DatabasePath};Pooling=False"))
        {
            await reader.OpenAsync(Cancel);
            await using var transaction = (SqliteTransaction)await reader.BeginTransactionAsync(Cancel);
            await using (var read = reader.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT count(*) FROM Users";
                await read.ExecuteScalarAsync(Cancel);
            }

            var busy = await CompatCalls.PutAsync(admin, "/api/v2/database/journal/DELETE", new { });

            Assert.Equal(HttpStatusCode.Conflict, busy.Status);
            Assert.Equal("error", busy.Result);
            Assert.StartsWith("The database is in use", busy.Message, StringComparison.Ordinal);
        }

        await SetJournalAsync(admin, original);
    }

    [Fact]
    public async Task The_php_mailer_test_uses_the_api_keys_level_and_the_callers_own_address()
    {
        await using var smtp = new FakeSmtpServer();
        await Factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(MailSettings.Section,
            new MailSettings { Host = "127.0.0.1", Port = smtp.Port, Security = MailSettings.SecurityNone, FromAddress = "homeport@example.test" }, Cancel));
        var address = $"{CompatCalls.Unique("co")}@example.test";
        var coAdminUser = await Factory.AddUserAsync(CompatCalls.Unique("mail-co"), GroupLevels.CoAdmin);
        await Factory.UpdateAsync(async db =>
        {
            await db.Users.Where(u => u.Id == coAdminUser.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Email, address), Cancel);
        });
        string key;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            key = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
        }

        using var coAdmin = await Factory.SignedInClientAsync(coAdminUser);
        using var guest = Factory.AnonymousClient();
        HttpRequestMessage WithKey() => new(HttpMethod.Get, new Uri("/api/v2/plugins/php-mailer/email/test", UriKind.Relative)) { Headers = { { "Token", key } } };

        (await CompatCalls.GetAsync(coAdmin, "/api/v2/plugins/php-mailer/email/test")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        var sent = await CompatCalls.SendAsync(coAdmin, WithKey());
        var keyAlone = await CompatCalls.SendAsync(guest, WithKey());

        sent.AssertSuccess($"Test email sent to {address}. Check that it arrived (and isn't in spam).");
        Assert.Equal("HomePort test email", (await smtp.WaitForAsync(mail => mail.To.Contains(address, StringComparison.Ordinal))).Subject);
        Assert.Contains(await Factory.AuditAsync("mail.test"), entry => entry.UserId == coAdminUser.Id);
        keyAlone.AssertError(HttpStatusCode.UnprocessableEntity, "email was not supplied");
    }
}