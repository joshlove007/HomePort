using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Import;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class OrganizrImportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_dry_run_reports_everything_and_writes_nothing()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: false);

        Assert.False(report.Applied);
        Assert.Equal(3, report.Count("Users").Created);
        Assert.Equal(5, report.Count("Tabs").Created);
        Assert.Contains("ldap.bindPassword", report.Secrets);
        Assert.Contains("examplePluginURL", report.UnmappedKeys);
        Assert.Contains(report.Mappings, m => m.From == "authBackendHost" && m.To == "settings ldap.hosts");
        await factory.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Users.ToListAsync(Cancel));
            Assert.Empty(await db.Tabs.ToListAsync(Cancel));
            Assert.Empty(await db.Secrets.ToListAsync(Cancel));
            // What the first start writes, nothing from the import.
            Assert.Equal([NewInstallDefaults.AvatarsSection, TabSandboxMigration.Marker], await db.Settings.Select(setting => setting.Name).ToListAsync(Cancel));
            Assert.Empty(await db.AuditLog.ToListAsync(Cancel));
        });
        Assert.False(Directory.Exists(Path.Combine(factory.DataPath, "images")));
        Assert.Equal([OrganizrImport.LockFileName], Directory.GetFileSystemEntries(Path.Combine(factory.DataPath, OrganizrImport.WorkFolderName)).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Apply_imports_groups_users_tabs_and_bookmarks_keeping_ids()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.True(report.Applied);
        await factory.UpdateAsync(async db =>
        {
            var groups = await db.Groups.OrderBy(g => g.Id).ToListAsync(Cancel);
            Assert.Equal([0, 1, 2, 3, 4, 5, 999], groups.Select(g => g.Id));
            Assert.Equal(4, Assert.Single(groups, g => g.IsDefault).Id);

            var users = await db.Users.OrderBy(u => u.Id).ToListAsync(Cancel);
            Assert.Equal(["admin", "alice", "carol"], users.Select(u => u.Username));
            // Global LDAP says what sign-in may try, not which imported people are directory accounts.
            Assert.All(users, u => Assert.Equal(OrganizrImport.ImportedAuthSource, u.AuthSource));
            Assert.All(users, u => Assert.True(u.IdentifiersTrusted));
            var ldapLinks = await db.ExternalLogins.Where(l => l.Provider == DirectoryIdentity.Provider).OrderBy(l => l.UserId).ToListAsync(Cancel);
            Assert.Empty(ldapLinks);
            Assert.Equal(OrganizrFixture.BcryptHash, users[0].PasswordHash);
            Assert.True(OrganizrImport.IsBcryptHash(users[0].PasswordHash));
            Assert.Equal("https://www.gravatar.com/avatar/0", users[0].Image);
            Assert.Equal("images/avatars/abc123.png", users[1].Image);
            // alice had Organizr's lock screen on; that isn't HomePort's admin lock.
            Assert.False(users[1].Locked);
            Assert.Equal(new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc), users[1].Created);
            Assert.Equal(GroupLevels.User, users[2].GroupId);
            Assert.Null(users[2].PasswordHash);

            var categories = await db.Categories.OrderBy(c => c.Order).ToListAsync(Cancel);
            Assert.Equal("Media & Fun", categories[1].Name);
            Assert.Equal(3, categories[1].CategoryId);
            Assert.Equal("fontawesome::film", categories[1].Image);
            Assert.True(Assert.Single(categories, c => c.IsDefault).CategoryId == 3);

            var tabs = await db.Tabs.OrderBy(t => t.Id).ToDictionaryAsync(t => t.Name, Cancel);
            Assert.Equal("/homepage", tabs["Homepage"].Url);
            Assert.Equal(TabType.Internal, tabs["Homepage"].Type);
            Assert.Equal("dashboard-icons::homepage", tabs["Homepage"].Image);
            Assert.Equal("/admin", tabs["Settings"].Url);
            Assert.Equal("dashboard-icons::plex", tabs["Plex"].Image);
            Assert.True(tabs["Plex"].IsDefault);
            Assert.Equal(3, tabs["Plex"].CategoryId);
            Assert.Equal(0, tabs["My App"].CategoryId);
            Assert.Equal(TabType.NewWindow, tabs["My App"].Type);
            Assert.Equal("images/tabs/myapp.png", tabs["My App"].Image);
            Assert.False(tabs["Legacy"].Enabled);
            Assert.All(tabs.Values, t => Assert.Equal(IframeSecurity.Recommended, t.IframeSecurity));

            Assert.Equal("Docs", Assert.Single(await db.Bookmarks.ToListAsync(Cancel)).Name);
            Assert.Equal("Links", Assert.Single(await db.BookmarkCategories.ToListAsync(Cancel)).Name);

            var plex = Assert.Single(await db.HomepageItems.ToListAsync(Cancel));
            Assert.Equal(("plex", true, 3, 4), (plex.Type, plex.Enabled, plex.Order, plex.RequiredGroupId));

            Assert.Empty(await db.Sessions.ToListAsync(Cancel));
            Assert.Equal("import.organizr", Assert.Single(await db.AuditLog.ToListAsync(Cancel)).Action);
        });

        Assert.True(File.Exists(Path.Combine(factory.DataPath, "images", "tabs", "myapp.png")));
        Assert.True(File.Exists(Path.Combine(factory.DataPath, "images", "avatars", "abc123.png")));
        Assert.Contains(report.Warnings, w => w.Message.Contains("'carol' is in group 42", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.Contains("'My App' is in category 99", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.Contains("group 'Admin'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Secrets_are_decrypted_and_re_protected_and_never_land_in_settings()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal(OrganizrFixture.BindPassword, await secrets.GetAsync("ldap.bindPassword", Cancel));
        Assert.Equal("fake-entra-secret", await secrets.GetAsync("oidc.entra.clientSecret", Cancel));
        Assert.Equal(OrganizrFixture.OrganizrHash, await secrets.GetAsync("compat.organizrHash", Cancel));
        Assert.Equal("fakeapikey0000000000", await secrets.GetAsync("compat.apiKey", Cancel));
        Assert.Equal("fake-plex-server-token", await secrets.GetAsync("homepage.plex.token", Cancel));
        Assert.Equal("fake-sonarr-token", await secrets.GetAsync("homepage.sonarr.token", Cancel));
        Assert.Equal("fake-example-plugin-token", await secrets.GetAsync("unmapped.examplePluginToken", Cancel));
        Assert.Contains("fake-nested-api-key", await secrets.GetAsync("unmapped.myPlugin", Cancel), StringComparison.Ordinal);
        Assert.Equal("FAKETOTPSECRET", await secrets.GetAsync("users.2.totpSecret", Cancel));
        // Sign-in uses imported TOTP secrets (see Re_importing_the_same_person...), and the report says so.
        Assert.Contains(report.Warnings, w => w.Message == "1 user(s) use two-factor sign-in; their TOTP secrets are stored encrypted and HomePort's sign-in asks for codes from the same authenticator app.");
        Assert.Equal("fake-user-plex-token", await secrets.GetAsync("users.2.plexToken", Cancel));

        // An enc value that won't decrypt was never encrypted: kept as written, and flagged.
        Assert.Equal("fake-never-encrypted", await secrets.GetAsync("homepage.unifi.password", Cancel));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("unifiPassword couldn't be decrypted", StringComparison.Ordinal));

        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        foreach (var section in await db.Settings.ToListAsync(Cancel))
        {
            Assert.DoesNotContain("fake-", section.Json, StringComparison.Ordinal);
            Assert.DoesNotContain(OrganizrFixture.OrganizrHash, section.Json, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("fake-", report.ToText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_land_in_the_documented_sections_with_organizr_defaults_filled_in()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: true);

        var ldap = await SectionAsync(factory, "ldap");
        Assert.True(ldap["enabled"]!.GetValue<bool>());
        Assert.Equal("both", ldap["mode"]!.GetValue<string>());
        Assert.Equal(["ldap://dc1.example.test", "ldaps://dc2.example.test"], ldap["hosts"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Equal("activeDirectory", ldap["directoryType"]!.GetValue<string>());

        var portal = await SectionAsync(factory, "portal");
        Assert.Equal("Test Portal", portal["title"]!.GetValue<string>());
        Assert.Equal("bottom", portal["unsortedTabs"]!.GetValue<string>());
        Assert.Contains("allow-scripts", portal["sandbox"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(portal["expandCategoriesByDefault"]!.GetValue<bool>());

        Assert.Equal(90, (await SectionAsync(factory, "signin"))["rememberMeDays"]!.GetValue<int>());
        Assert.Equal(["openid", "profile", "email", "User.Read"], (await SectionAsync(factory, "oidc.entra"))["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.True((await SectionAsync(factory, "bookmarks"))["pluginEnabled"]!.GetValue<bool>());
        Assert.Equal("11111111-2222-3333-4444-555555555555", (await SectionAsync(factory, "compat"))["uuid"]!.GetValue<string>());

        var sonarr = await SectionAsync(factory, "homepage.sonarr");
        Assert.Equal("http://sonarr.example.test", sonarr["url"]!.GetValue<string>());
        Assert.False(sonarr["unmonitored"]!.GetValue<bool>());
        Assert.Equal(60000, sonarr["queueRefreshMs"]!.GetValue<int>());
        Assert.Equal(14, (await SectionAsync(factory, "homepage.calendar"))["pastDays"]!.GetValue<int>());

        var unmapped = await SectionAsync(factory, OrganizrImport.UnmappedSection);
        Assert.Equal("http://plugin.example.test", unmapped["examplePluginURL"]!.GetValue<string>());
        Assert.Equal("x", unmapped["installedPlugins"]!["0"]!.GetValue<string>());
        Assert.Null(unmapped["examplePluginToken"]);
        Assert.Null(unmapped["sonarrURL"]);
        Assert.Null(unmapped["myPlugin"]);
        Assert.Null(unmapped["title"]);

        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: passwords go to the directory without TLS", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.Contains("for 90 days", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("Organizr's default is used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Php_mailer_registration_and_recovery_keys_land_in_the_email_and_self_service_settings_and_secrets()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("\t'title' => 'Test Portal',", $$"""
            	'title' => 'Test Portal',
            	'PHPMAILER-enabled' => true,
            	'PHPMAILER-smtpHost' => 'smtp.example.test',
            	'PHPMAILER-smtpHostPort' => '465',
            	'PHPMAILER-smtpHostType' => 'ssl',
            	'PHPMAILER-smtpHostUsername' => 'mailer',
            	'PHPMAILER-smtpHostPassword' => '{{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-smtp-password")}}',
            	'PHPMAILER-smtpHostSenderName' => 'Portal',
            	'PHPMAILER-smtpHostSenderEmail' => 'portal@example.test',
            	'PHPMAILER-domain' => 'https://portal.example.test',
            	'PHPMAILER-verifyCert' => false,
            	'PHPMAILER-emailTemplateReset' => '<p>{user}</p>',
            	'registrationPassword' => '{{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-registration-password")}}',
            	'disableRecoverPass' => 'true',
            	'customForgotPassText' => 'Ask the admin.',
            """);

        var report = await RunAsync(factory, organizr, apply: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var mail = await store.GetAsync<HomePort.Web.Mail.MailSettings>(HomePort.Web.Mail.MailSettings.Section, Cancel);
        Assert.Equal(("smtp.example.test", 465, HomePort.Web.Mail.MailSettings.SecurityTls, "mailer"), (mail.Host, mail.Port, mail.Security, mail.Username));
        Assert.Equal(("Portal", "portal@example.test", "https://portal.example.test"), (mail.FromName, mail.FromAddress, mail.PortalUrl));
        var selfService = await store.GetAsync<HomePort.Web.SelfService.SelfServiceSettings>(HomePort.Web.SelfService.SelfServiceSettings.Section, Cancel);
        Assert.False(selfService.RecoveryEnabled);
        Assert.Equal(HomePort.Web.SelfService.SelfServiceSettings.RegistrationPassword, selfService.Registration);
        Assert.Equal("Ask the admin.", selfService.RecoveryText);

        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal("fake-smtp-password", await secrets.GetAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, Cancel));
        Assert.Equal("fake-registration-password", await secrets.GetAsync(HomePort.Web.SelfService.SelfServiceSettings.RegistrationPasswordSecret, Cancel));
        Assert.False(await secrets.ExistsAsync("unmapped.PHPMAILER-smtpHostPassword", Cancel));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("Organizr didn't check the mail server's certificate", StringComparison.Ordinal));

        var unmapped = await SectionAsync(factory, OrganizrImport.UnmappedSection);
        Assert.NotNull(unmapped["PHPMAILER-emailTemplateReset"]);
        foreach (var key in new[] { "PHPMAILER-enabled", "PHPMAILER-smtpHost", "PHPMAILER-verifyCert", "registrationPassword", "disableRecoverPass", "hideRegistration" })
        {
            Assert.Null(unmapped[key]);
        }

        await factory.UpdateAsync(async db =>
        {
            foreach (var section in await db.Settings.ToListAsync(Cancel))
            {
                Assert.DoesNotContain("fake-", section.Json, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public async Task With_php_mailer_off_and_registration_hidden_homeports_email_stays_and_registration_is_off()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("\t'title' => 'Test Portal',", $$"""
            	'title' => 'Test Portal',
            	'PHPMAILER-smtpHost' => 'smtp.example.test',
            	'PHPMAILER-smtpHostPassword' => '{{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-smtp-password")}}',
            	'registrationPassword' => 'fake-wizard-plain',
            	'hideRegistration' => true,
            """);
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings { Host = "homeport-smtp.example.test", FromAddress = "hp@example.test" });
            await store.SaveAsync(HomePort.Web.SelfService.SelfServiceSettings.Section, new HomePort.Web.SelfService.SelfServiceSettings { Registration = HomePort.Web.SelfService.SelfServiceSettings.RegistrationOpen });
        });
        await using (var before = factory.Services.CreateAsyncScope())
        {
            await before.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, "fake-homeport-mail", Cancel);
        }

        await RunAsync(factory, organizr, apply: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        Assert.Equal("homeport-smtp.example.test", (await store.GetAsync<HomePort.Web.Mail.MailSettings>(HomePort.Web.Mail.MailSettings.Section, Cancel)).Host);
        var selfService = await store.GetAsync<HomePort.Web.SelfService.SelfServiceSettings>(HomePort.Web.SelfService.SelfServiceSettings.Section, Cancel);
        Assert.Equal((true, HomePort.Web.SelfService.SelfServiceSettings.RegistrationOff), (selfService.RecoveryEnabled, selfService.Registration));
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal("fake-homeport-mail", await secrets.GetAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, Cancel));
        // Kept for a later email feature, as a secret like every unmapped password.
        Assert.Equal("fake-smtp-password", await secrets.GetAsync("unmapped.PHPMAILER-smtpHostPassword", Cancel));
        Assert.Equal("smtp.example.test", (await SectionAsync(factory, OrganizrImport.UnmappedSection))["PHPMAILER-smtpHost"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("password file", "homeport-smtp.example.test", true)]
    [InlineData("secrets skipped", "homeport-smtp.example.test", true)]
    [InlineData("password file", "smtp.example.test", false)]
    public async Task A_mail_password_the_import_does_not_replace_never_follows_organizrs_server(string kept, string savedHost, bool keepsServer)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        UseMailer(organizr, domain: "https://portal.example.test");
        var file = kept == "password file" ? "file:/run/secrets/homeport-mail" : string.Empty;
        await SaveMailAsync(factory, new HomePort.Web.Mail.MailSettings
        {
            Host = savedHost, Port = 465, Security = HomePort.Web.Mail.MailSettings.SecurityTls, Username = "hp-user", PasswordFile = file, FromAddress = "hp@example.test",
        });

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = kept == "secrets skipped" });

        await using var scope = factory.Services.CreateAsyncScope();
        var mail = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<HomePort.Web.Mail.MailSettings>(HomePort.Web.Mail.MailSettings.Section, Cancel);
        var password = await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, Cancel);
        if (keepsServer)
        {
            Assert.Equal((savedHost, "hp-user", file, "fake-homeport-mail"), (mail.Host, mail.Username, mail.PasswordFile, password));
            Assert.Contains(report.Warnings, w => w.Message.StartsWith("mail: HomePort keeps its own mail server", StringComparison.Ordinal));
        }
        else
        {
            // The same server: Organizr's password is adopted, and the old file reference no longer wins over it.
            Assert.Equal(("smtp.example.test", "mailer", string.Empty, "fake-smtp-password"), (mail.Host, mail.Username, mail.PasswordFile, password));
        }

        Assert.Equal(("portal@example.test", "https://portal.example.test"), (mail.FromAddress, mail.PortalUrl));
    }

    [Fact]
    public async Task A_portal_url_from_before_goes_when_organizr_has_no_usable_domain()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        UseMailer(organizr, domain: "not a url");
        await SaveMailAsync(factory, new HomePort.Web.Mail.MailSettings { Host = "smtp.example.test", PortalUrl = "https://old-portal.example.test" });

        await RunAsync(factory, organizr, apply: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var mail = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<HomePort.Web.Mail.MailSettings>(HomePort.Web.Mail.MailSettings.Section, Cancel);
        Assert.Equal(string.Empty, mail.PortalUrl);
    }

    private static void UseMailer(OrganizrFixture organizr, string domain) =>
        organizr.EditConfig("\t'title' => 'Test Portal',", $$"""
            	'title' => 'Test Portal',
            	'PHPMAILER-enabled' => true,
            	'PHPMAILER-smtpHost' => 'smtp.example.test',
            	'PHPMAILER-smtpHostPort' => '465',
            	'PHPMAILER-smtpHostType' => 'ssl',
            	'PHPMAILER-smtpHostUsername' => 'mailer',
            	'PHPMAILER-smtpHostPassword' => '{{OrganizrFixture.Encrypt(OrganizrFixture.OrganizrHash, "fake-smtp-password")}}',
            	'PHPMAILER-smtpHostSenderEmail' => 'portal@example.test',
            	'PHPMAILER-domain' => '{{domain}}',
            """);

    private static async Task SaveMailAsync(HomePortFactory factory, HomePort.Web.Mail.MailSettings mail)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(HomePort.Web.Mail.MailSettings.Section, mail, Cancel);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, "fake-homeport-mail", Cancel);
    }

    [Fact]
    public async Task Existing_properties_of_a_section_are_kept()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "portal", Json = """{"title":"Old","theme":"dark"}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        var portal = await SectionAsync(factory, "portal");
        Assert.Equal("Test Portal", portal["title"]!.GetValue<string>());
        Assert.Equal("dark", portal["theme"]!.GetValue<string>());
    }

    [Fact]
    public async Task Running_it_again_updates_instead_of_duplicating()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        await RunAsync(factory, organizr, apply: true);
        var second = await RunAsync(factory, organizr, apply: true);

        Assert.Equal((0, 3), (second.Count("Users").Created, second.Count("Users").Updated));
        Assert.Equal((0, 5), (second.Count("Tabs").Created, second.Count("Tabs").Updated));
        var sections = second.Count("Settings sections");
        Assert.Equal((0, sections.Read), (sections.Created, sections.Updated));
        Assert.True(sections.Read > 10);
        Assert.DoesNotContain(second.Warnings, w => w.Message.Contains("instead of", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            Assert.Equal(3, await db.Users.CountAsync(Cancel));
            Assert.Equal(2, await db.Categories.CountAsync(Cancel));
            Assert.Single(await db.HomepageItems.ToListAsync(Cancel));
        });
    }

    [Fact]
    public async Task Sessions_come_over_only_when_asked_and_only_unexpired_ones_of_known_users()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });

        var count = report.Count("Sessions");
        Assert.Equal((3, 1, 2), (count.Read, count.Created, count.Skipped));
        await factory.UpdateAsync(async db =>
        {
            var session = Assert.Single(await db.Sessions.ToListAsync(Cancel));
            Assert.Equal(OrganizrImport.ImportedSessionId(OrganizrFixture.ImportedToken), session.Id);
            Assert.Equal(2, session.UserId);
            Assert.Equal(new DateTime(2999, 1, 1, 0, 0, 0, DateTimeKind.Utc), session.Expires);
            Assert.Equal("192.0.2.10", session.IpAddress);
        });
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("Organizr sessions are carried over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Skipping_secrets_stores_none()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });

        Assert.Empty(report.Secrets);
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("myPlugin holds secrets, so it was dropped", StringComparison.Ordinal));
        Assert.Null((await SectionAsync(factory, OrganizrImport.UnmappedSection))["myPlugin"]);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Secrets.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Skipping_secrets_keeps_the_address_a_stored_credential_goes_to()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        organizr.EditConfig("'sonarrURL' => 'http://sonarr.example.test'", "'sonarrURL' => 'http://other.example.test', 'sonarrDisableCertCheck' => true");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });

        // The kept token would otherwise go to Organizr's new address, without a certificate check.
        var sonarr = await SectionAsync(factory, "homepage.sonarr");
        Assert.Equal(("http://sonarr.example.test", false), (sonarr["url"]!.GetValue<string>(), sonarr["disableCertCheck"]!.GetValue<bool>()));
        Assert.Equal("fake-sonarr-token", await SecretAsync(factory, "homepage.sonarr.token"));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("homepage.sonarr: kept HomePort's saved url, disableCertCheck instead of Organizr's", StringComparison.Ordinal));

        // With no stored credential nothing is bound to the address, so Organizr's is imported.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().RemoveAsync("homepage.sonarr.token", Cancel);
        }

        report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });
        Assert.Equal("http://other.example.test", (await SectionAsync(factory, "homepage.sonarr"))["url"]!.GetValue<string>());
        Assert.DoesNotContain(report.Warnings, w => w.Message.StartsWith("homepage.sonarr: kept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Skipping_secrets_keeps_the_directory_and_identity_provider_a_stored_secret_goes_to()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        var hosts = (await SectionAsync(factory, "ldap"))["hosts"]!.ToJsonString();
        organizr.EditConfig("'authBackendHost' => 'ldap://dc1.example.test, ldaps://dc2.example.test'", "'authBackendHost' => 'ldap://other.example.test'");
        organizr.EditConfig("'oidcEntraEnabled' => true,", "'oidcEntraEnabled' => true, 'oidcEntraDiscoveryUrl' => 'https://other.example.test/.well-known/openid-configuration',");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });

        Assert.Equal(hosts, (await SectionAsync(factory, "ldap"))["hosts"]!.ToJsonString());
        Assert.Equal("", (await SectionAsync(factory, "oidc.entra"))["discoveryUrl"]?.GetValue<string>() ?? "");
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: kept HomePort's saved hosts", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("oidc.entra: kept HomePort's saved discoveryUrl", StringComparison.Ordinal));
        Assert.Equal(OrganizrFixture.BindPassword, await SecretAsync(factory, "ldap.bindPassword"));
    }

    [Fact]
    public async Task A_full_import_keeps_the_address_a_credential_read_from_a_file_goes_to()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "sso.jellyfin",
                Json = new JsonObject { ["url"] = "https://jellyfin.example.test", ["apiKeyFile"] = "file:/run/secrets/synthetic" }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.EditConfig("'title' => 'Test Portal',", "'title' => 'Test Portal', 'jellyfinURL' => 'https://other.example.test',");

        var report = await RunAsync(factory, organizr, apply: true);

        // The file wins over the key the import stores, so Organizr's address would get the Docker secret.
        var jellyfin = await SectionAsync(factory, "sso.jellyfin");
        Assert.Equal(("https://jellyfin.example.test", "file:/run/secrets/synthetic"), (jellyfin["url"]!.GetValue<string>(), jellyfin["apiKeyFile"]!.GetValue<string>()));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith(
            "sso.jellyfin: kept HomePort's saved url instead of Organizr's, because HomePort reads the credential from the file named in sso.jellyfin.apiKeyFile", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("homeport-client", "organizr-client", true)]
    [InlineData("homeport-client", "homeport-client", false)]
    [InlineData("", "organizr-client", false)]
    public async Task What_a_switched_off_provider_was_trusted_with_goes_off_when_organizr_has_another(string own, string client, bool goesOff)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "oidc.synology",
                Json = new JsonObject
                {
                    ["enabled"] = false, ["discoveryUrl"] = "https://nas.example.test/.well-known/openid-configuration", ["clientId"] = own,
                    ["linkAdmins"] = true, ["trustUsernames"] = true, ["twoFactorAcr"] = "strong",
                }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.EditConfig("'title' => 'Test Portal',",
            "'title' => 'Test Portal', 'oidcSynologyDiscoveryUrl' => 'https://nas.example.test/.well-known/openid-configuration', " +
            $"'oidcSynologyClientId' => '{client}', 'oidcSynologyClientSecret' => 'fake-organizr-client',");

        var report = await RunAsync(factory, organizr, apply: true);

        var saved = await SectionAsync(factory, "oidc.synology");
        Assert.Equal(client, (string?)saved["clientId"]);
        Assert.Equal(own != client, saved["connectionChanged"] is not null);
        Assert.Equal((!goesOff, !goesOff, goesOff ? string.Empty : "strong"), ((bool)saved["linkAdmins"]!, (bool)saved["trustUsernames"]!, (string?)saved["twoFactorAcr"]));
        // Never saved, this one is on unless somebody turns it off.
        Assert.Equal(!goesOff, (bool?)saved["trustProviderTwoFactor"] ?? true);
        Assert.Equal(goesOff, report.Warnings.Any(w => w.Message.StartsWith("oidc.synology: switched off trusting its two-factor", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Secrets_bound_to_a_kept_address_are_neither_replaced_nor_removed()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "sso.seerr",
                Json = new JsonObject { ["url"] = "https://seerr.example.test", ["fallbackUser"] = "homeport-user", ["fallbackPasswordFile"] = "file:/run/secrets/synthetic" }.ToJsonString(),
            });
            db.Settings.Add(new SettingsSection
            {
                Name = "oidc.synology",
                Json = new JsonObject
                {
                    ["discoveryUrl"] = "https://nas.example.test/.well-known/openid-configuration", ["clientId"] = "homeport-client",
                    ["clientSecretFile"] = "file:/run/secrets/synthetic",
                }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SecretStore>();
            await store.SetAsync("sso.seerr.apiKey", "synthetic-homeport-key", Cancel);
            await store.SetAsync("sso.seerr.fallbackPassword", "synthetic-homeport-fallback", Cancel);
            await store.SetAsync("oidc.synology.clientSecret", "synthetic-homeport-client", Cancel);
        }

        // Organizr has other addresses, a key for its own Seerr (and no fallback password), and its own Synology secret.
        organizr.EditConfig("'title' => 'Test Portal',",
            "'title' => 'Test Portal', 'overseerrURL' => 'https://other.example.test', 'overseerrToken' => 'fake-organizr-seerr-key', " +
            "'overseerrFallbackUser' => 'organizr-user', 'oidcSynologyDiscoveryUrl' => 'https://other.example.test/.well-known/openid-configuration', " +
            "'oidcSynologyClientId' => 'organizr-client', 'oidcSynologyClientSecret' => 'fake-organizr-client',");

        var report = await RunAsync(factory, organizr, apply: true);

        // The file keeps the saved address, so Organizr's key (or its missing fallback password) must not reach it.
        Assert.Equal("https://seerr.example.test", (await SectionAsync(factory, "sso.seerr"))["url"]!.GetValue<string>());
        Assert.Equal("synthetic-homeport-key", await SecretAsync(factory, "sso.seerr.apiKey"));
        Assert.Equal("synthetic-homeport-fallback", await SecretAsync(factory, "sso.seerr.fallbackPassword"));
        Assert.Equal("https://nas.example.test/.well-known/openid-configuration", (await SectionAsync(factory, "oidc.synology"))["discoveryUrl"]!.GetValue<string>());
        Assert.Equal("synthetic-homeport-client", await SecretAsync(factory, "oidc.synology.clientSecret"));
        // Whom the kept secrets belong to stays too: never HomePort's secret with Organizr's client id or user.
        Assert.Equal("homeport-client", (await SectionAsync(factory, "oidc.synology"))["clientId"]!.GetValue<string>());
        Assert.Equal("homeport-user", (await SectionAsync(factory, "sso.seerr"))["fallbackUser"]!.GetValue<string>());
        Assert.DoesNotContain("sso.seerr.apiKey", report.Secrets);
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("overseerrToken wasn't imported", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("oidcSynologyClientSecret wasn't imported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Imported_accounts_are_linked_when_only_tls_options_of_the_same_directory_were_kept()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "ldap",
                Json = new JsonObject { ["hosts"] = new JsonArray("ldap://dc1.example.test", "ldaps://dc2.example.test"), ["useStartTls"] = true }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("ldap.bindPassword", "synthetic-homeport-bind", Cancel);
        }

        // Only the directory signs people in, and Organizr's config would drop StartTLS: the import keeps it.
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });

        // Same servers, so the same directory: accounts are linked as usual and the admin can still sign in.
        Assert.True((await SectionAsync(factory, "ldap"))["useStartTls"]!.GetValue<bool>());
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: kept HomePort's saved", StringComparison.Ordinal) && w.Message.Contains("useStartTls", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("weren't linked to a directory", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var admin = await db.Users.SingleAsync(u => u.Username == "admin", Cancel);
            Assert.Equal(DirectoryIdentity.Provider, admin.AuthSource);
            Assert.True(await db.ExternalLogins.AnyAsync(l => l.Provider == DirectoryIdentity.Provider && l.UserId == admin.Id, Cancel));
        });
    }

    [Fact]
    public async Task Imported_accounts_arent_linked_to_a_kept_directory_that_isnt_organizrs()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "ldap", Json = new JsonObject { ["hosts"] = new JsonArray("ldap://homeport-dc.example.test") }.ToJsonString() });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("ldap.bindPassword", "synthetic-homeport-bind", Cancel);
        }

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });

        // HomePort's directory isn't the one Organizr signed these people in with: a same-named person there isn't them.
        Assert.Equal("[\"ldap://homeport-dc.example.test\"]", (await SectionAsync(factory, "ldap"))["hosts"]!.ToJsonString());
        await factory.UpdateAsync(async db =>
        {
            Assert.False(await db.ExternalLogins.AnyAsync(l => l.Provider == DirectoryIdentity.Provider, Cancel));
            Assert.NotEqual(DirectoryIdentity.Provider, (await db.Users.SingleAsync(u => u.Username == "admin", Cancel)).AuthSource);
        });
        Assert.Contains(report.Warnings, w => w.Message.Contains("imported user(s) weren't linked to a directory", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_config_without_organizr_hash_is_refused()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await File.WriteAllTextAsync(organizr.ConfigPath, "<?php return ['uuid' => 'x'];", Cancel);

        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: false));

        Assert.Contains("organizrHash", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_that_isnt_sqlite_is_refused()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await File.WriteAllTextAsync(organizr.DatabasePath, "not a database, just text that is long enough to have a header", Cancel);

        await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: false));
    }

    [Fact]
    public async Task HomePort_accounts_with_an_organizr_users_id_are_never_touched()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await SeedOwnAdminAsync(factory);
        var before = await factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == 1, Cancel));

        // The command line has no signed-in admin, so this has to hold without one.
        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });

        var imported = 0;
        await factory.UpdateAsync(async db =>
        {
            var own = await db.Users.AsNoTracking().SingleAsync(u => u.Id == 1, Cancel);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before), System.Text.Json.JsonSerializer.Serialize(own));
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == "own-session" && !s.Revoked, Cancel));
            Assert.Equal("entra", (await db.ExternalLogins.SingleAsync(l => l.UserId == 1, Cancel)).Provider);
            Assert.Equal(1, (await db.SpeedtestResults.SingleAsync(Cancel)).UserId);

            var admin = await db.Users.SingleAsync(u => u.Username == "admin", Cancel);
            imported = admin.Id;
            // Past every id Organizr uses, and past those HomePort ever used.
            Assert.True(admin.Id > 3);
            Assert.Equal(OrganizrFixture.BcryptHash, admin.PasswordHash);
            Assert.Equal(GroupLevels.Admin, admin.GroupId);
            Assert.Equal("1", (await db.ExternalLogins.SingleAsync(l => l.UserId == admin.Id && l.Provider == OrganizrImport.ImportProvenanceProvider, Cancel)).Subject);
            Assert.Equal(["alice", "carol"], await db.Users.Where(u => u.Id == 2 || u.Id == 3).OrderBy(u => u.Id).Select(u => u.Username).ToListAsync(Cancel));
            admin.Disabled = true;
            await db.SaveChangesAsync(Cancel);
        });
        Assert.Equal("own-totp", await SecretAsync(factory, "users.1.totpSecret"));
        Assert.Contains(report.Warnings, w => w.Message == $"User 'admin' gets id {imported} instead of 1, because HomePort account 'local-admin' has that id. 'local-admin' stays as it is.");

        // Importing again finds the same person under their new id.
        var again = await RunAsync(factory, organizr, apply: true);
        Assert.Equal((0, 3), (again.Count("Users").Created, again.Count("Users").Updated));
        Assert.DoesNotContain(again.Warnings, w => w.Message.Contains("instead of 1", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            Assert.Equal(4, await db.Users.CountAsync(Cancel));
            Assert.True((await db.Users.SingleAsync(u => u.Id == imported, Cancel)).Disabled);
        });
        Assert.Equal("own-totp", await SecretAsync(factory, "users.1.totpSecret"));
    }

    [Fact]
    public async Task What_comes_with_a_user_follows_the_new_id_and_a_second_import_adds_nothing()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        organizr.Execute("CREATE TABLE chatroom (id INTEGER PRIMARY KEY, username TEXT, gravatar TEXT, uid TEXT, date DATETIME, ip TEXT, message TEXT)");
        organizr.Execute("INSERT INTO chatroom VALUES (7, 'alice', NULL, 'u1', '2026-02-01 10:00:00', '198.51.100.8', 'Hi')");
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 2, Username = "local-user", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        await SetSecretAsync(factory, "users.2.plexToken", "own-plex");

        var ids = new List<int>();
        var totals = new List<(int Users, int Links, int Chats, int Tabs, int Bookmarks, int Categories, int Secrets)>();
        for (var run = 0; run < 2; run++)
        {
            await RunAsync(factory, organizr, apply: true);
            await factory.UpdateAsync(async db =>
            {
                var alice = await db.Users.SingleAsync(u => u.Username == "alice", Cancel);
                ids.Add(alice.Id);
                Assert.Equal((GroupLevels.User, DirectoryIdentity.Provider, "images/avatars/abc123.png"), (alice.GroupId, alice.AuthSource, alice.Image));
                Assert.Equal([DirectoryIdentity.Provider, OrganizrImport.ImportProvenanceProvider],
                    await db.ExternalLogins.Where(l => l.UserId == alice.Id).Select(l => l.Provider).OrderBy(p => p).ToListAsync(Cancel));
                Assert.Equal(alice.Id, (await db.ChatMessages.SingleAsync(Cancel)).UserId);
                Assert.False(await db.ExternalLogins.AnyAsync(l => l.UserId == 2, Cancel));
                totals.Add((await db.Users.CountAsync(Cancel), await db.ExternalLogins.CountAsync(Cancel), await db.ChatMessages.CountAsync(Cancel), await db.Tabs.CountAsync(Cancel),
                    await db.Bookmarks.CountAsync(Cancel), await db.BookmarkCategories.CountAsync(Cancel), await db.Secrets.CountAsync(Cancel)));
            });
        }

        Assert.NotEqual(2, ids[0]);
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(totals[0], totals[1]);
        Assert.Equal("fake-user-plex-token", await SecretAsync(factory, $"users.{ids[0]}.plexToken"));
        Assert.Equal("FAKETOTPSECRET", await SecretAsync(factory, $"users.{ids[0]}.totpSecret"));
        Assert.Equal("own-plex", await SecretAsync(factory, "users.2.plexToken"));
        Assert.Null(await SecretAsync(factory, "users.2.totpSecret"));
    }

    [Theory]
    [InlineData(2, "rescue", null)]
    [InlineData(500, "alice", null)]
    [InlineData(500, "rescue", "alice@example.test")]
    [InlineData(500, "rescue", "alice")]
    public async Task The_local_account_is_never_taken_over_by_id_name_or_address(int id, string name, string? other)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            var local = new User
            {
                Id = id, Username = name, GroupId = GroupLevels.Admin, Created = DateTime.UtcNow, IsLocalAccount = true, DirectorySignInDisabled = true,
                Email = other?.Contains('@', StringComparison.Ordinal) == true ? other : null, PrincipalName = other?.Contains('@', StringComparison.Ordinal) == false ? other : null,
            };
            local.PasswordHash = LocalPasswords.Hash(local, "Own-admin-pass-1");
            db.Users.Add(local);
            await db.SaveChangesAsync(Cancel);
        });
        await SetSecretAsync(factory, $"users.{id}.totpSecret", "own-totp");
        var before = await factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Cancel));

        // Again too: by then the import knows whom it brought over.
        for (var run = 0; run < 2; run++)
        {
            await RunAsync(factory, organizr, apply: true);
            var after = await factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Cancel));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before), System.Text.Json.JsonSerializer.Serialize(after));
            Assert.Equal("own-totp", await SecretAsync(factory, $"users.{id}.totpSecret"));
            Assert.False(await factory.QueryAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == id, Cancel)));
        }
    }

    [Fact]
    public async Task A_homeport_admin_with_the_same_name_as_organizrs_keeps_the_account()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await SeedOwnAdminAsync(factory, "Admin");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { ActorUserId = 1, ActorUsername = "Admin" });

        Assert.Contains(report.Warnings, w => w.Message == "Skipped user 'admin': HomePort account 1 already has that name, and stays as it is.");
        await factory.UpdateAsync(async db =>
        {
            var own = await db.Users.SingleAsync(u => u.Id == 1, Cancel);
            Assert.Equal("Admin", own.Username);
            Assert.True(LocalPasswords.Verify(own, "Own-admin-pass-1", out _));
            Assert.False(await db.ExternalLogins.AnyAsync(l => l.UserId == 1 && l.Provider == OrganizrImport.ImportProvenanceProvider, Cancel));
        });
        Assert.Equal("own-totp", await SecretAsync(factory, "users.1.totpSecret"));
    }

    [Fact]
    public async Task An_organizr_user_doesnt_take_the_sign_in_address_of_a_homeport_account()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await SeedOwnAdminAsync(factory);
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == 1).ExecuteDeleteAsync(Cancel));
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 500, Username = "local-admin", Email = "Admin@example.test", PrincipalName = "carol", GroupId = GroupLevels.Admin, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        // Two accounts with one address would sign in neither by it, and "carol" would sign in someone else.
        Assert.Contains(report.Warnings, w => w.Message == "User 'admin' is imported without an email address: HomePort account 500 already has it.");
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("Skipped user 'carol': HomePort account 500", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Null((await db.Users.SingleAsync(u => u.Username == "admin", Cancel)).Email));
    }

    [Fact]
    public async Task The_imported_admin_who_runs_it_again_keeps_the_password_and_two_factor_set_in_homeport()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            var admin = await db.Users.SingleAsync(u => u.Id == 1, Cancel);
            admin.PasswordHash = LocalPasswords.Hash(admin, "Own-admin-pass-1");
            await db.SaveChangesAsync(Cancel);
        });
        await SetSecretAsync(factory, "users.1.totpSecret", "own-totp");
        organizr.Execute("UPDATE users SET group_id = 0 WHERE id = 2");
        organizr.Execute("UPDATE users SET group_id = 4 WHERE id = 1");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { ActorUserId = 1, ActorUsername = "admin" });

        Assert.Contains(report.Warnings, w => w.Message.StartsWith("User 'admin' is the account running this import, so it stays as it is", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var admin = await db.Users.SingleAsync(u => u.Id == 1, Cancel);
            Assert.True(LocalPasswords.Verify(admin, "Own-admin-pass-1", out _));
            Assert.Equal(GroupLevels.Admin, admin.GroupId);
            Assert.Equal(GroupLevels.Admin, (await db.Users.SingleAsync(u => u.Id == 2, Cancel)).GroupId);
        });
        Assert.Equal("own-totp", await SecretAsync(factory, "users.1.totpSecret"));
    }

    [Fact]
    public async Task A_homeport_admin_still_signs_in_after_importing_directory_only_sign_in()
    {
        var directory = new FakeLdapGateway();
        directory.Accounts["admin"] = "Dir-pass-1";
        using var factory = new HomePortFactory { ConfigureServices = s => s.AddSingleton<LdapGateway>(directory) };
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        await factory.UpdateAsync(async db =>
        {
            foreach (var (id, name, group) in new[] { (1, "local-admin", GroupLevels.Admin), (60, "local-user", GroupLevels.User) })
            {
                var user = new User { Id = id, Username = name, GroupId = group, Created = DateTime.UtcNow };
                user.PasswordHash = LocalPasswords.Hash(user, "Own-admin-pass-1");
                db.Users.Add(user);
            }

            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { ActorUserId = 1, ActorUsername = "local-admin" });
        using var own = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "local-admin"), ("password", "Own-admin-pass-1"));
        using var user = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "local-user"), ("password", "Own-admin-pass-1"));

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        // Organizr's rule still goes for everyone who isn't an Admin.
        Assert.Equal(HttpStatusCode.Unauthorized, user.StatusCode);
        Assert.Contains(report.Warnings, w => w.Message.Contains("'local-admin' becomes a local account", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_import_after_which_its_own_admin_couldnt_sign_in_is_refused()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(LdapSettings.Section,
                new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = ["ldaps://dc-own.example.test"] }, Cancel);
            db.Users.Add(new User { Id = 1, Username = "local-admin", GroupId = GroupLevels.Admin, AuthSource = DirectoryIdentity.Provider, Created = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = DirectoryIdentity.Issuer(["ldaps://dc-own.example.test"], false, string.Empty), Subject = "local-admin", UserId = 1, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        var options = new ImportOptions { ActorUserId = 1, ActorUsername = "local-admin" };

        var dryRun = await RunAsync(factory, organizr, apply: false, options);
        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true, options));

        Assert.Contains("you couldn't sign in with your own account", error.Message, StringComparison.Ordinal);
        Assert.Contains(dryRun.Warnings, w => w.Message.StartsWith("Applying would fail: After this import you", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal("local-admin", (await db.Users.SingleAsync(Cancel)).Username));
    }

    [Fact]
    public async Task An_imported_person_never_gets_a_deleted_accounts_id_or_what_still_names_it()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await SeedOwnAdminAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.Users.AddRange(new User { Id = 2, Username = "dana", GroupId = GroupLevels.User, Created = DateTime.UtcNow }, new User { Id = 3, Username = "eve", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
            db.GatedApps.Add(new GatedApp { Host = "vault.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin, AllowedUserIds = [2] });
            await db.SaveChangesAsync(Cancel);
            // As a version that didn't tidy up left it.
            await db.Users.Where(u => u.Id == 2).ExecuteDeleteAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);
        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var alice = await db.Users.SingleAsync(u => u.Username == "alice", Cancel);
            Assert.True(alice.Id > 3);
            Assert.DoesNotContain(alice.Id, (await db.GatedApps.SingleAsync(Cancel)).AllowedUserIds);
            Assert.Equal(5, await db.Users.CountAsync(Cancel));
        });
        Assert.Contains(report.Warnings, w => w.Message.Contains("User 'alice' gets id", StringComparison.Ordinal) && w.Message.Contains("because a deleted HomePort account may have had that id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Imported_tabs_and_bookmarks_never_get_a_deleted_ones_id()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Id = 2, Name = "Gone", Url = "https://gone.example.test", GroupId = GroupLevels.User });
            db.Bookmarks.Add(new Bookmark { Id = 1, Name = "Gone", Url = "https://gone.example.test", GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
            await db.Tabs.Where(t => t.Id == 2).ExecuteDeleteAsync(Cancel);
            await db.Bookmarks.ExecuteDeleteAsync(Cancel);
            // What was set up for the deleted tab, and a tab left behind by a deleted category.
            db.GatedApps.Add(new GatedApp { Host = "vault.example.test", BackendUrl = "http://192.0.2.1", TabId = 2 });
            db.Tabs.Add(new Tab { Id = 9, Name = "Left behind", Url = "https://left.example.test", CategoryId = 3, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);
        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var plex = await db.Tabs.SingleAsync(t => t.Name == "Plex", Cancel);
            Assert.True(plex.Id > 9);
            Assert.False(await db.Tabs.AnyAsync(t => t.Id == 2, Cancel));
            Assert.True((await db.Bookmarks.SingleAsync(Cancel)).Id > 1);
            var category = await db.Categories.SingleAsync(c => c.Name == "Media & Fun", Cancel);
            Assert.NotEqual(3, category.CategoryId);
            Assert.Equal(category.CategoryId, plex.CategoryId);
        });
    }

    [Fact]
    public async Task An_imported_group_doesnt_get_what_a_deleted_group_of_that_level_was_allowed()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "vault.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin, AllowedGroupIds = [5, GroupLevels.CoAdmin] });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db => Assert.Equal([GroupLevels.CoAdmin], (await db.GatedApps.SingleAsync(Cancel)).AllowedGroupIds));
        Assert.Contains(report.Warnings, w => w.Message.Contains("'Family'", StringComparison.Ordinal) && w.Message.Contains("vault.example.test", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("'oidcEntraEnabled' => true", "'oidcEntraEnabled' => false")]
    [InlineData("'oidcEntraEnabled' => true", "'oidcEntraEnabled' => true, 'oidcEnabled' => true, 'oidcEntraTenantId' => 'other.example.test', 'oidcEntraClientId' => 'theirs'")]
    [InlineData("'oidcEntraEnabled' => true", "'oidcEntraEnabled' => true, 'oidcEnabled' => true, 'oidcEntraTenantId' => 'own.example.test', 'oidcEntraClientId' => 'ours', 'oidcEntraClientSecretExpires' => '2020-01-01'")]
    public async Task Single_sign_on_set_up_in_homeport_keeps_working(string from, string to)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig(from, to);
        await SeedSsoAdminAsync(factory);
        var before = await SectionAsync(factory, "oidc.entra");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { ActorUserId = 1, ActorUsername = "sso-admin" });

        Assert.True((bool)(await SectionAsync(factory, "oidc"))["enabled"]!);
        Assert.True(JsonNode.DeepEquals(before, await SectionAsync(factory, "oidc.entra")));
        Assert.Equal("own-secret", await SecretAsync(factory, "oidc.entra.clientSecret"));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("oidc.entra: kept as set up in HomePort", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_provider_homeport_turned_off_doesnt_count_as_an_admins_way_in()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("UPDATE users SET group_id = 4 WHERE id = 1");
        await SeedSsoAdminAsync(factory, enabled: false);

        var dryRun = await RunAsync(factory, organizr, apply: false);
        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));

        Assert.Contains(dryRun.Warnings, w => w.Message.StartsWith("Applying would fail: After this import no account in the Admin group could sign in", StringComparison.Ordinal));
        Assert.Contains("Admin group", error.Message, StringComparison.Ordinal);
        await factory.UpdateAsync(async db => Assert.Equal("sso-admin", (await db.Users.SingleAsync(Cancel)).Username));
    }

    [Fact]
    public async Task A_directory_set_up_in_homeport_stays_on_when_organizr_had_none()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'internal'");
        await SeedOwnAdminAsync(factory);
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(LdapSettings.Section,
            new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc-own.example.test"] }, Cancel));
        await SetSecretAsync(factory, "ldap.bindPassword", "own-bind");
        var before = await SectionAsync(factory, "ldap");

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.True(JsonNode.DeepEquals(before, await SectionAsync(factory, "ldap")));
        Assert.Equal("own-bind", await SecretAsync(factory, "ldap.bindPassword"));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: kept as set up in HomePort", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.False(await db.ExternalLogins.AnyAsync(l => l.Provider == DirectoryIdentity.Provider, Cancel)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Importing_again_leaves_an_admins_password_and_two_factor_alone(bool withTwoFactor)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("UPDATE users SET group_id = 1 WHERE id = 2");
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            foreach (var user in await db.Users.Where(u => u.Id < 3).ToListAsync(Cancel))
            {
                user.PasswordHash = LocalPasswords.Hash(user, "New-pass-word-1");
                user.PasswordFromDirectory = false;
            }

            await db.SaveChangesAsync(Cancel);
        });
        if (withTwoFactor)
        {
            await SetSecretAsync(factory, "users.1.totpSecret", "own-totp");
            await SetSecretAsync(factory, "users.2.totpSecret", "own-totp");
        }
        else
        {
            await factory.UpdateAsync(db => db.Secrets.Where(s => s.Name == "users.2.totpSecret").ExecuteDeleteAsync(Cancel));
        }

        // No actor, as from the command line.
        var check = await RunAsync(factory, organizr, apply: false);
        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            foreach (var user in await db.Users.Where(u => u.Id < 3).ToListAsync(Cancel))
            {
                Assert.True(LocalPasswords.Verify(user, "New-pass-word-1", out _));
                Assert.False(user.PasswordFromDirectory);
            }
        });
        Assert.Equal(withTwoFactor ? "own-totp" : null, await SecretAsync(factory, "users.1.totpSecret"));
        Assert.Equal(withTwoFactor ? "own-totp" : null, await SecretAsync(factory, "users.2.totpSecret"));
        Assert.Contains(check.Warnings, w => w.Message.StartsWith("Admin 'admin' keeps the " + (withTwoFactor ? "password and two-factor sign-in" : "password") + " they have in HomePort", StringComparison.Ordinal));
        Assert.Contains(check.Warnings, w => w.Message.StartsWith("Co-Admin 'alice' keeps the password and two-factor sign-in they have in HomePort", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_untouched_admin_still_follows_organizr_and_nothing_is_reported()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        var changed = OrganizrFixture.BcryptHash[..^1] + "9";
        organizr.Execute($"UPDATE users SET password = '{changed}' WHERE id = 1");

        var report = await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db => Assert.Equal(changed, (await db.Users.SingleAsync(u => u.Id == 1, Cancel)).PasswordHash));
        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("they have in HomePort", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_check_counts_accounts_whose_password_stops_working()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        await SeedOwnAdminAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.Users.AddRange(
                new User { Id = 60, Username = "frank", GroupId = GroupLevels.User, PasswordHash = "x", Created = DateTime.UtcNow },
                new User { Id = 61, Username = "gina", GroupId = GroupLevels.CoAdmin, PasswordHash = "x", Created = DateTime.UtcNow },
                new User { Id = 62, Username = "hugo", GroupId = GroupLevels.User, PasswordHash = "x", DirectorySignInDisabled = true, Created = DateTime.UtcNow },
                new User { Id = 63, Username = "ivy", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var check = await RunAsync(factory, organizr, apply: false);

        Assert.Contains(check.Warnings, w => w.Message.StartsWith("2 other HomePort accounts can't sign in with their HomePort password after this import, because sign-in uses the directory only: 'frank', 'gina'.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_provider_that_only_works_after_the_import_isnt_an_admins_way_in_yet()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("UPDATE users SET group_id = 4 WHERE id = 1");
        organizr.EditConfig("'oidcEntraEnabled' => true", "'oidcEntraEnabled' => true, 'oidcEnabled' => true, 'oidcEntraTenantId' => 'own.example.test', 'oidcEntraClientId' => 'ours'");
        await SeedSsoAdminAsync(factory);
        await factory.UpdateAsync(db => db.Secrets.ExecuteDeleteAsync(Cancel));

        await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));
    }

    [Fact]
    public async Task The_same_directory_keeps_the_bind_password_homeport_uses()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SetSecretAsync(factory, "ldap.bindPassword", "own-bind");
        await SeedDirectoryAdminAsync(factory);
        organizr.Execute("UPDATE users SET group_id = 4 WHERE id = 1");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { ActorUserId = 500, ActorUsername = "dir-admin" });

        Assert.Equal("own-bind", await SecretAsync(factory, "ldap.bindPassword"));
        Assert.Contains(report.Warnings, w => w.Message.Contains("secret ldap.bindPassword stays as it is", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_directory_sign_in_the_import_changes_isnt_counted_as_an_admins_way_in()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryAdminAsync(factory);
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'both', 'ldapBindUsername' => 'someone-else'");
        var options = new ImportOptions { ActorUserId = 500, ActorUsername = "dir-admin" };

        var check = await RunAsync(factory, organizr, apply: false, options);
        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true, options));

        Assert.Contains(check.Warnings, w => w.Message.StartsWith("Applying would fail: After this import you", StringComparison.Ordinal));
        Assert.Contains("Choose Make local", error.Message, StringComparison.Ordinal);
    }

    // An Admin who signs in through the directory HomePort uses now, and in no other way.
    private static Task SeedDirectoryAdminAsync(HomePortFactory factory) => factory.UpdateAsync(async db =>
    {
        db.Users.Add(new User { Id = 500, Username = "dir-admin", GroupId = GroupLevels.Admin, AuthSource = DirectoryIdentity.Provider, Created = DateTime.UtcNow });
        db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = DirectoryIdentity.Issuer(["ldap://dc1.example.test, ldaps://dc2.example.test"], false, string.Empty), Subject = "dir-admin", UserId = 500, Linked = DateTime.UtcNow });
        await db.SaveChangesAsync(Cancel);
    });

    private static async Task SeedSsoAdminAsync(HomePortFactory factory, bool enabled = true)
    {
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 1, Username = "sso-admin", GroupId = GroupLevels.Admin, Created = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = "entra", Issuer = "https://login.microsoftonline.com/own.example.test/v2.0", Subject = "owner", UserId = 1, Linked = DateTime.UtcNow });
            db.Settings.Add(new SettingsSection { Name = "oidc", Json = $$"""{"enabled":{{(enabled ? "true" : "false")}}}""", Updated = DateTime.UtcNow });
            db.Settings.Add(new SettingsSection { Name = "oidc.entra", Json = """{"enabled":true,"tenantId":"own.example.test","clientId":"ours","clientAuth":"secret"}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        await SetSecretAsync(factory, "oidc.entra.clientSecret", "own-secret");
    }

    private static async Task SeedOwnAdminAsync(HomePortFactory factory, string username = "local-admin")
    {
        await factory.UpdateAsync(async db =>
        {
            var own = new User { Id = 1, Username = username, Email = "owner@example.test", GroupId = GroupLevels.Admin, Created = DateTime.UtcNow, LastLogin = DateTime.UtcNow, DisplayName = "Owner", PrincipalName = "owner.principal@example.test", OtherEmails = "owner.alias@example.test", DonorId = "owners-donor-id", TotpRecoveryCodes = "AB", TotpLastStep = 5 };
            own.PasswordHash = LocalPasswords.Hash(own, "Own-admin-pass-1");
            db.Users.Add(own);
            db.Sessions.Add(new Session { Id = "own-session", UserId = 1, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            db.ExternalLogins.Add(new ExternalLogin { Provider = "entra", Issuer = "https://issuer.example.test", Subject = "owner", UserId = 1, Linked = DateTime.UtcNow });
            db.SpeedtestResults.Add(new SpeedtestResult { UserId = 1, Username = username, Time = DateTime.UtcNow, DownloadMbps = 1 });
            await db.SaveChangesAsync(Cancel);
        });
        await SetSecretAsync(factory, "users.1.totpSecret", "own-totp");
    }

    private static async Task SetSecretAsync(HomePortFactory factory, string name, string value)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Cancel);
    }

    [Fact]
    public async Task Imported_addresses_another_account_lists_as_other_addresses_are_kept_by_both()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 500, Username = "lists-them", Created = DateTime.UtcNow, OtherEmails = "admin@example.test\nalice@example.test" });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            Assert.Equal("alice@example.test", (await db.Users.SingleAsync(u => u.Username == "alice", Cancel)).Email);
            Assert.Equal("admin@example.test\nalice@example.test", (await db.Users.SingleAsync(u => u.Id == 500, Cancel)).OtherEmails);
        });
    }

    [Fact]
    public async Task An_imported_account_doesnt_inherit_speed_test_results_of_a_deleted_one()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            var old = new User { Id = 2, Username = "old-alice", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            db.Users.Add(old);
            db.SpeedtestResults.Add(new SpeedtestResult { UserId = 2, Username = "old-alice", Time = DateTime.UtcNow, DownloadMbps = 1 });
            await db.SaveChangesAsync(Cancel);

            await UserRules.DeleteAsync(db, old, Cancel);

            Assert.Null((await db.SpeedtestResults.AsNoTracking().SingleAsync(r => r.Username == "old-alice", Cancel)).UserId);
            // What a deletion from before HomePort detached results left behind.
            db.SpeedtestResults.Add(new SpeedtestResult { UserId = 2, Username = "older-alice", Time = DateTime.UtcNow, DownloadMbps = 2 });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var alice = await db.Users.SingleAsync(u => u.Username == "alice", Cancel);
            Assert.NotEqual(2, alice.Id);
            Assert.False(await db.SpeedtestResults.AnyAsync(r => r.UserId == alice.Id, Cancel));
            Assert.Equal(2, await db.SpeedtestResults.CountAsync(Cancel));
        });
    }

    [Fact]
    public async Task Sessions_attach_only_to_users_imported_in_this_run()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        // Organizr's alice (id 2) is skipped because the name is taken; id 77 exists only in HomePort.
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 50, Username = "alice", Created = DateTime.UtcNow });
            db.Users.Add(new User { Id = 77, Username = "local-only", Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });

        Assert.Equal(0, report.Count("Sessions").Created);
        Assert.Equal(1, report.Count("Users").Skipped);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Sessions.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task A_widget_whose_enabled_key_is_gone_is_turned_off_on_reimport()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);

        // Organizr drops keys that equal their default, so turning Plex off removes the key.
        var lines = (await File.ReadAllLinesAsync(organizr.ConfigPath, Cancel)).Where(line => !line.Contains("homepagePlex", StringComparison.Ordinal));
        await File.WriteAllLinesAsync(organizr.ConfigPath, lines, Cancel);
        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var plex = await db.HomepageItems.SingleAsync(i => i.Type == "plex", Cancel);
            Assert.False(plex.Enabled);
            Assert.Equal(GroupLevels.CoAdmin, plex.RequiredGroupId);
        });
    }

    // What an Admin may have set up in HomePort before importing, on the ids Organizr's rows have.
    private static Task AddOwnRowsAsync(HomePortFactory factory) => factory.UpdateAsync(async db =>
    {
        db.Categories.Add(new Category { CategoryId = 3, Name = "Tools", Order = 9, IsDefault = true });
        db.Tabs.Add(new Tab { Id = 2, Name = "Wiki", Url = "https://wiki.example.test", CategoryId = 3, GroupId = GroupLevels.CoAdmin, Enabled = true, IsDefault = true, Order = 7, Image = "fontawesome::book" });
        db.BookmarkCategories.Add(new BookmarkCategory { CategoryId = 1, Name = "Work", IsDefault = true });
        db.Bookmarks.Add(new Bookmark { Id = 1, Name = "Payroll", Url = "https://payroll.example.test", CategoryId = 1, GroupId = GroupLevels.Admin });
        db.Groups.Add(new Group { Id = 5, Name = "Contractors", Image = "fontawesome::user" });
        (await db.Groups.SingleAsync(g => g.Id == GroupLevels.PowerUser, Cancel)).Name = "Crew";
        db.ChatMessages.Add(new ChatMessage { Id = 7, Time = DateTime.UtcNow, Username = "ann", Text = "Mine" });
        await db.SaveChangesAsync(Cancel);
    });

    private static async Task<string> OwnRowsAsync(HomePortFactory factory)
    {
        var rows = string.Empty;
        await factory.UpdateAsync(async db => rows = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            await db.Categories.SingleAsync(c => c.Name == "Tools", Cancel),
            await db.Tabs.SingleAsync(t => t.Id == 2, Cancel),
            await db.BookmarkCategories.SingleAsync(c => c.Name == "Work", Cancel),
            await db.Bookmarks.SingleAsync(b => b.Id == 1, Cancel),
            await db.Groups.SingleAsync(g => g.Id == 5, Cancel),
            await db.Groups.SingleAsync(g => g.Id == GroupLevels.PowerUser, Cancel),
            await db.ChatMessages.SingleAsync(m => m.Id == 7, Cancel),
        }));
        return rows;
    }

    [Fact]
    public async Task What_was_made_in_homeport_stays_and_organizrs_rows_get_new_ids_once()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("CREATE TABLE chatroom (id INTEGER PRIMARY KEY, username TEXT, gravatar TEXT, uid TEXT, date DATETIME, ip TEXT, message TEXT)");
        organizr.Execute("INSERT INTO chatroom VALUES (7, 'alice', NULL, 'u1', '2026-02-01 10:00:00', '198.51.100.8', 'Hi')");
        await AddOwnRowsAsync(factory);
        var before = await OwnRowsAsync(factory);

        var first = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(before, await OwnRowsAsync(factory));
        Assert.Equal((5, 0, 1), (first.Count("Tabs").Created, first.Count("Tabs").Updated, first.Count("Tabs").Kept));
        Assert.Equal((1, 0, 1), (first.Count("Bookmarks").Created, first.Count("Bookmarks").Updated, first.Count("Bookmarks").Kept));
        Assert.Equal((1, 1, 1), (first.Count("Categories").Kept, first.Count("Bookmark categories").Kept, first.Count("Chat messages").Kept));
        Assert.Equal(2, first.Count("Groups").Kept);
        Assert.Contains(first.Warnings, w => w.Message.StartsWith("Tabs with a new id, because one in HomePort has or had theirs: 'Homepage', 'Plex'.", StringComparison.Ordinal));
        Assert.Contains(first.Warnings, w => w.Message.Contains("'Contractors' (level 5, 'Family' in Organizr)", StringComparison.Ordinal) && w.Message.Contains("'Crew' (level 3", StringComparison.Ordinal));
        Assert.Contains("  Kept", first.ToText(), StringComparison.Ordinal);
        var ids = await CheckAsync();

        organizr.Execute("UPDATE tabs SET url = 'https://plex2.example.test' WHERE id = 2");
        var second = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(before, await OwnRowsAsync(factory));
        Assert.Equal((0, 5, 1), (second.Count("Tabs").Created, second.Count("Tabs").Updated, second.Count("Tabs").Kept));
        Assert.Equal((0, 0, 0, 0), (second.Count("Categories").Created, second.Count("Bookmark categories").Created, second.Count("Bookmarks").Created, second.Count("Chat messages").Created));
        Assert.Equal(ids, await CheckAsync());
        await factory.UpdateAsync(async db => Assert.Equal("https://plex2.example.test", (await db.Tabs.SingleAsync(t => t.Name == "Plex", Cancel)).Url));

        async Task<(int, int, int, int)> CheckAsync()
        {
            (int, int, int, int) found = default;
            await factory.UpdateAsync(async db =>
            {
                var plex = await db.Tabs.SingleAsync(t => t.Name == "Plex", Cancel);
                var media = await db.Categories.SingleAsync(c => c.Name == "Media & Fun", Cancel);
                var docs = await db.Bookmarks.SingleAsync(b => b.Name == "Docs", Cancel);
                var links = await db.BookmarkCategories.SingleAsync(c => c.Name == "Links", Cancel);
                Assert.Equal((media.CategoryId, links.CategoryId), (plex.CategoryId, docs.CategoryId));
                Assert.Equal((false, false, false), (plex.IsDefault, media.IsDefault, links.IsDefault));
                Assert.Equal((6, 3, 2, 2, 2), (await db.Tabs.CountAsync(Cancel), await db.Categories.CountAsync(Cancel), await db.Bookmarks.CountAsync(Cancel),
                    await db.BookmarkCategories.CountAsync(Cancel), await db.ChatMessages.CountAsync(Cancel)));
                found = (plex.Id, media.CategoryId, docs.Id, links.CategoryId);
            });
            return found;
        }
    }

    [Fact]
    public async Task The_check_says_who_would_get_a_homeport_groups_access_before_anything_is_written()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Groups.AddRange(new Group { Id = 5, Name = "Contractors" }, new Group { Id = 42, Name = "Board" }, new Group { Id = 50, Name = "Empty" });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'alice'");
        organizr.Execute("INSERT INTO users SELECT id + 100, 'person' || id, password, NULL, NULL, 'Family', 5, 0, NULL, NULL, 'internal' FROM users");

        var check = await RunAsync(factory, organizr, apply: false);

        Assert.False(check.Applied);
        await factory.UpdateAsync(async db => Assert.False(await db.Users.AnyAsync(u => u.Username == "alice", Cancel)));
        Assert.StartsWith("4 people from Organizr get HomePort's group 'Contractors' and can open everything that group can, because it has level 5, the level of their Organizr group 'Family': 'alice', 'person1'", check.Warnings[0].Message, StringComparison.Ordinal);
        Assert.StartsWith("1 person from Organizr gets HomePort's group 'Board' and can open everything that group can, because it has level 42, their level in Organizr, where no group has it: 'carol'.", check.Warnings[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(check.Warnings, w => w.Message.Contains("'Empty'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task People_who_get_a_homeport_group_of_the_same_name_are_named_too_but_only_when_they_join()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "family" });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'alice'");

        var check = await RunAsync(factory, organizr, apply: false);
        await AgreeAndApplyAsync(factory, organizr);
        var again = await RunAsync(factory, organizr, apply: false);

        Assert.StartsWith("1 person from Organizr gets HomePort's group 'family' and can open everything that group can", check.Warnings[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(again.Warnings, w => w.Message.Contains("can open everything", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Trusted", "api", true)]
    [InlineData("Family", "api", true)]
    [InlineData("Trusted", "older version", true)]
    [InlineData("Family", "older version", true)]
    [InlineData("Trusted", "older version", false)]
    [InlineData("Family", "older version", false)]
    public async Task A_group_made_after_an_imported_one_was_deleted_is_homeports_own(string name, string deletedBy, bool recorded)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("boss", GroupLevels.Admin));
        if (deletedBy == "api")
        {
            using var deleted = await admin.DeleteAsync(new Uri("/api/v2/groups/5", UriKind.Relative), Cancel);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        await factory.UpdateAsync(async db =>
        {
            if (deletedBy != "api")
            {
                // An older version knew nothing about the record; it did write the audit log.
                await db.Groups.Where(g => g.Id == 5).ExecuteDeleteAsync(Cancel);
                db.AuditLog.Add(new AuditEntry { Action = "group.delete", Detail = "Group 5 'Family'", Time = DateTime.UtcNow });
                db.AuditLog.Add(new AuditEntry { Action = "group.create", Detail = $"Group 5 '{name}'", Time = DateTime.UtcNow });
            }

            if (!recorded)
            {
                await db.Settings.Where(s => s.Name == OrganizrImport.MadeSection).ExecuteDeleteAsync(Cancel);
            }

            db.Groups.Add(new Group { Id = 5, Name = name, Image = "images/groups/own.png" });
            db.GatedApps.Add(new GatedApp { Host = "vault.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin, AllowedGroupIds = [5] });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'alice'");

        var check = await RunAsync(factory, organizr, apply: false);
        await AgreeAndApplyAsync(factory, organizr);
        await RunAsync(factory, organizr, apply: true);

        Assert.StartsWith($"1 person from Organizr gets HomePort's group '{name}' and can open everything that group can", check.Warnings[0].Message, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            var group = await db.Groups.SingleAsync(g => g.Id == 5, Cancel);
            Assert.Equal((name, "images/groups/own.png"), (group.Name, group.Image));
        });
    }

    [Fact]
    public async Task Nobody_gets_into_a_group_of_homeports_own_without_a_yes_for_exactly_that()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "Trusted" });
            db.GatedApps.Add(new GatedApp { Host = "vault.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin, AllowedGroupIds = [5] });
            db.GatedApps.Add(new GatedApp { Host = "wiki.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = 42 });
            db.GatedApps.Add(new GatedApp
            {
                Host = "tool.example.test",
                BackendUrl = "http://192.0.2.1",
                MinGroupId = GroupLevels.Admin,
                PathRules = [new GatePathRule { Prefix = "/public", Access = GatePathAccess.SignIn, MinGroupId = 5 }],
            });
            db.GatedApps.Add(new GatedApp { Host = "admin.example.test", BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin });
            db.Tabs.Add(new Tab { Id = 90, Name = "Safe", Url = "https://vault.example.test", GroupId = 5, Enabled = true });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'alice'");

        async Task<ImportReport> RefusedAsync(ImportOptions? options)
        {
            var refused = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true, options));
            await factory.UpdateAsync(async db =>
            {
                Assert.False(await db.Users.AnyAsync(u => u.Username == "alice", Cancel));
                Assert.False(await db.AuditLog.AnyAsync(a => a.Action == "import.organizr", Cancel));
            });
            Assert.False(refused.Report!.Applied);
            return refused.Report;
        }

        var check = await RunAsync(factory, organizr, apply: false);
        var joining = Assert.Single(check.Joining);
        Assert.Equal((5, "Trusted", "Family"), (joining.Level, joining.Group, joining.InOrganizr));
        Assert.Equal(["alice"], joining.People);
        Assert.Equal(["tool.example.test", "vault.example.test", "wiki.example.test"], joining.Apps);
        Assert.Contains("Safe", joining.Tabs);

        Assert.Equal(check.JoiningKey, (await RefusedAsync(null)).JoiningKey);
        await RefusedAsync(new ImportOptions { LetPeopleJoin = ["Board", "Family"] });

        // Someone else in it since the check, and then an app it opens.
        var agreed = new ImportOptions { JoiningAgreed = check.JoiningKey };
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'carol'");
        Assert.Equal(["alice", "carol"], Assert.Single((await RefusedAsync(agreed)).Joining).People.Order());
        organizr.Execute("UPDATE users SET group_id = 4 WHERE username = 'carol'");
        await factory.UpdateAsync(async db =>
        {
            (await db.GatedApps.SingleAsync(a => a.Host == "admin.example.test", Cancel)).AllowedGroupIds = [5];
            await db.SaveChangesAsync(Cancel);
        });
        var now = await RefusedAsync(agreed);

        var applied = await RunAsync(factory, organizr, apply: true, new ImportOptions { JoiningAgreed = now.JoiningKey });
        Assert.True(applied.Applied);
        Assert.Single(applied.Joining);
        // They're in now, so there's nothing to agree to any more.
        Assert.Empty((await RunAsync(factory, organizr, apply: true)).Joining);
        await factory.UpdateAsync(async db => Assert.Equal(5, (await db.Users.SingleAsync(u => u.Username == "alice", Cancel)).GroupId));
    }

    [Fact]
    public async Task The_command_stops_before_people_get_into_homeports_own_group_and_goes_on_when_it_is_named()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "Trusted" });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("UPDATE users SET group_id = 5 WHERE username = 'alice'");
        for (var i = 0; i < 12; i++)
        {
            organizr.Execute($"INSERT INTO users (id, username, group_id) VALUES ({100 + i}, 'person{i}', 5)");
        }

        async Task<(int ExitCode, string Output)> CommandAsync(params string[] more)
        {
            using var output = new StringWriter();
            var command = ImportCli.Parse(["--db", organizr.DatabasePath, "--config", organizr.ConfigPath, .. more])!;
            return (await ImportCli.RunAsync(command, factory.Services, factory.DataPath, output), output.ToString());
        }

        var check = await CommandAsync();
        var stopped = await CommandAsync("--apply");
        await factory.UpdateAsync(async db => Assert.False(await db.Users.AnyAsync(u => u.Username == "alice", Cancel)));
        var agreed = await CommandAsync("--apply", "--let-people-join", "trusted");

        Assert.Equal((0, 1, 0), (check.ExitCode, stopped.ExitCode, agreed.ExitCode));
        Assert.StartsWith("Import failed: People from Organizr would get into groups set up in HomePort", stopped.Output, StringComparison.Ordinal);
        foreach (var text in new[] { check.Output, stopped.Output })
        {
            Assert.Contains("'Trusted' (level 5, 'Family' in Organizr)", text, StringComparison.Ordinal);
            Assert.Contains("13 people: alice, person0", text, StringComparison.Ordinal);
            Assert.Contains("person11", text, StringComparison.Ordinal);
            Assert.Contains("--let-people-join <group name>", text, StringComparison.Ordinal);
        }

        await factory.UpdateAsync(async db => Assert.Equal(13, await db.Users.CountAsync(u => u.GroupId == 5, Cancel)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_directory_only_import_says_how_to_make_an_admin_and_goes_on_with_one(bool directoryOnlyAlready)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        organizr.Execute("UPDATE users SET group_id = 4 WHERE username = 'admin'");
        if (directoryOnlyAlready)
        {
            await factory.UpdateAsync(async db =>
            {
                db.Settings.Add(new SettingsSection { Name = "ldap", Json = """{"mode":"external"}""", Updated = DateTime.UtcNow });
                await db.SaveChangesAsync(Cancel);
            });
        }

        var refused = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));
        var admin = await factory.AddUserAsync("olive", GroupLevels.Admin);
        await factory.UpdateAsync(async db =>
        {
            // What 'admin create-admin' and 'admin make-local' set.
            var olive = await db.Users.SingleAsync(u => u.Id == admin.Id, Cancel);
            olive.PasswordHash = UserRules.HashPassword(olive, "Correct-horse-1");
            (olive.AuthSource, olive.DirectorySignInDisabled) = (UserRules.LocalSource, true);
            await db.SaveChangesAsync(Cancel);
        });

        Assert.Contains("'admin create-admin <user>' and then 'admin make-local <user>'", refused.Message, StringComparison.Ordinal);
        Assert.True((await RunAsync(factory, organizr, apply: true)).Applied);
    }

    [Fact]
    public async Task An_imported_group_renamed_in_homeport_keeps_its_name_and_one_renamed_in_organizr_follows()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        organizr.Execute("""UPDATE groups SET "group" = 'Relatives' WHERE group_id = 5""");
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            var family = await db.Groups.SingleAsync(g => g.Id == 5, Cancel);
            Assert.Equal("Relatives", family.Name);
            family.Name = "Close family";
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db => Assert.Equal("Close family", (await db.Groups.SingleAsync(g => g.Id == 5, Cancel)).Name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_replaced_deleted_imported_rows_is_homeports_own(bool recorded)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Remove(await db.Tabs.SingleAsync(t => t.Name == "Plex", Cancel));
            db.Bookmarks.Remove(await db.Bookmarks.SingleAsync(Cancel));
            db.Categories.Remove(await db.Categories.SingleAsync(c => c.CategoryId == 3, Cancel));
            db.BookmarkCategories.Remove(await db.BookmarkCategories.SingleAsync(c => c.CategoryId == 1, Cancel));
            await UserRules.DeleteAsync(db, await db.Users.SingleAsync(u => u.Username == "alice", Cancel), Cancel);
            await db.SaveChangesAsync(Cancel);

            // The same names, and the keys HomePort hands out again.
            var tab = new Tab { Name = "Plex", Url = "https://own.example.test", CategoryId = 3 };
            var category = new Category { CategoryId = 3, Name = "Media & Fun", Image = "images/own.png" };
            var links = new BookmarkCategory { CategoryId = 1, Name = "Links", Order = 7 };
            var bookmark = new Bookmark { Name = "Docs", Url = "https://own.example.test", CategoryId = 1 };
            var alice = new User { Username = "alice", GroupId = GroupLevels.PowerUser, Created = DateTime.UtcNow };
            db.AddRange(tab, category, links, bookmark, alice);
            await db.SaveChangesAsync(Cancel);
            db.AuditLog.AddRange(
                new AuditEntry { Action = "category.create", Detail = $"Category {category.Id} 'Media & Fun'", Time = DateTime.UtcNow },
                new AuditEntry { Action = "bookmark-category.create", Detail = $"Bookmark category {links.Id} 'Links'", Time = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
            if (!recorded)
            {
                await db.Settings.Where(s => s.Name == OrganizrImport.MadeSection).ExecuteDeleteAsync(Cancel);
            }
        });

        await RunAsync(factory, organizr, apply: true);
        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            Assert.Equal(["https://own.example.test", "https://plex.example.test"], await db.Tabs.Where(t => t.Name.StartsWith("Plex")).OrderBy(t => t.Url).Select(t => t.Url).ToListAsync(Cancel));
            Assert.Equal("images/own.png", (await db.Categories.SingleAsync(c => c.Name == "Media & Fun", Cancel)).Image);
            Assert.Equal(7, (await db.BookmarkCategories.SingleAsync(c => c.Name == "Links", Cancel)).Order);
            Assert.Equal(2, await db.Bookmarks.CountAsync(Cancel));
            Assert.Equal(GroupLevels.PowerUser, (await db.Users.SingleAsync(u => u.Username == "alice", Cancel)).GroupId);
        });
    }

    [Fact]
    public async Task A_default_group_chosen_in_homeport_stays_and_a_start_up_tab_nobody_chose_is_reported()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            (await db.Groups.SingleAsync(g => g.Id == GroupLevels.User, Cancel)).IsDefault = false;
            db.Groups.Add(new Group { Id = 600, Name = "Visitors", IsDefault = true });
            db.Tabs.Add(new Tab { Id = 50, Name = "Wiki", Url = "https://wiki.example.test" });
            await db.SaveChangesAsync(Cancel);
        });

        var first = await RunAsync(factory, organizr, apply: true);
        var second = await RunAsync(factory, organizr, apply: true);

        foreach (var report in new[] { first, second })
        {
            Assert.Contains(report.Warnings, w => w.Message.StartsWith("New accounts still get the group 'Visitors'", StringComparison.Ordinal));
        }

        Assert.Contains(first.Warnings, w => w.Message.StartsWith("'Plex' opens first now", StringComparison.Ordinal));
        Assert.DoesNotContain(second.Warnings, w => w.Message.Contains("opens first now", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal(600, (await db.Groups.SingleAsync(g => g.IsDefault, Cancel)).Id));
    }

    [Fact]
    public async Task Rows_imported_before_there_was_a_record_are_still_recognised_unless_they_became_something_else()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == OrganizrImport.MadeSection).ExecuteDeleteAsync(Cancel);
            (await db.Tabs.SingleAsync(t => t.Id == 2, Cancel)).Name = "Movies";
            var app = await db.Tabs.SingleAsync(t => t.Id == 3, Cancel);
            (app.Name, app.Url) = ("Notes", "https://notes.example.test");
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal((1, 4, 1), (report.Count("Tabs").Created, report.Count("Tabs").Updated, report.Count("Tabs").Kept));
        Assert.Equal((0, 0, 0), (report.Count("Categories").Created, report.Count("Bookmarks").Created, report.Count("Groups").Kept));
        await factory.UpdateAsync(async db =>
        {
            Assert.Equal("Plex", (await db.Tabs.SingleAsync(t => t.Id == 2, Cancel)).Name);
            Assert.Equal("https://notes.example.test", (await db.Tabs.SingleAsync(t => t.Id == 3, Cancel)).Url);
        });
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"\ud800":1}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":5}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":null}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":{"tabs":"x"}}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":{"tabs":null}}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":{"groups":{"10":10},"groupNames":null}}""")]
    [InlineData("""{"another-install":{"tabs":{"7":70}},"UUID":{"groups":{"10":10},"groupNames":{"10":null}}}""")]
    public async Task A_damaged_record_stops_the_import_before_it_changes_anything(string damaged)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        var uuid = Assert.Single(await SectionAsync(factory, OrganizrImport.MadeSection)).Key;
        damaged = damaged.Replace("UUID", uuid, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            (await db.Settings.SingleAsync(s => s.Name == OrganizrImport.MadeSection, Cancel)).Json = damaged;
            // Would be made again.
            db.Tabs.Remove(await db.Tabs.SingleAsync(t => t.Id == 2, Cancel));
            await db.SaveChangesAsync(Cancel);
        });
        var before = await StateAsync();

        foreach (var apply in new[] { false, true })
        {
            var stopped = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply));
            Assert.Contains("record of earlier imports", stopped.Message, StringComparison.Ordinal);
            Assert.Contains("Restore a backup", stopped.Message, StringComparison.Ordinal);
            Assert.Equal(before, await StateAsync());
        }

        Task<string> StateAsync() => factory.QueryAsync(async db => string.Join('\n',
            (await db.Settings.AsNoTracking().OrderBy(s => s.Name).ToListAsync(Cancel)).Select(s => $"{s.Name} {s.Json} {s.Updated:O}")
                .Concat((await db.Tabs.AsNoTracking().OrderBy(t => t.Id).ToListAsync(Cancel)).Select(t => $"{t.Id} {t.Name} {t.Url}"))
                .Append($"{await db.Users.CountAsync(Cancel)} {await db.Categories.CountAsync(Cancel)} {await db.Bookmarks.CountAsync(Cancel)} {await db.AuditLog.CountAsync(Cancel)}")));
    }

    /// <summary>An earlier version kept no names.</summary>
    [Fact]
    public async Task A_record_without_group_names_still_imports()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Name == OrganizrImport.MadeSection, Cancel);
            var record = JsonNode.Parse(row.Json)!.AsObject();
            Assert.True(Assert.Single(record).Value!.AsObject().Remove("groupNames"));
            row.Json = record.ToJsonString();
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);
        Assert.True(Assert.Single(await SectionAsync(factory, OrganizrImport.MadeSection)).Value!.AsObject().ContainsKey("groupNames"));
    }

    [Fact]
    public async Task The_report_names_every_damaged_section_once_and_changes_none()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        // What the import brings, what it only looks at, and what it has nothing for.
        string[] sections = ["compat", "gate", "homepage.plex", "ldap", "mail", "nobodys", "oidc", "portal", "signin", "tabs.dock", "unmapped"];
        const string Damaged = """{"\ud800":1}""";
        await factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => sections.Contains(s.Name)).ExecuteDeleteAsync(Cancel);
            db.Settings.AddRange(sections.Select(name => new SettingsSection { Name = name, Json = Damaged, Updated = DateTime.UtcNow }));
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.All(sections, name => Assert.Single(report.Warnings, w => w.Message.StartsWith(name + ": ", StringComparison.Ordinal) && w.Message.Contains("HomePort can't read", StringComparison.Ordinal)));
        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("ud800", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal(sections, await db.Settings.Where(s => s.Json == Damaged).Select(s => s.Name).OrderBy(name => name).ToListAsync(Cancel)));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"apps":{"3":{}},"other":"\ud800"}""")]
    public async Task While_nobody_can_tell_which_tabs_are_docked_no_tab_is_changed(string docks)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(t => t.Id == 3, Cancel)).Url = "https://app.portal.example.test";
            db.Settings.Add(new SettingsSection { Name = "tabs.dock", Json = docks, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal((0, 0), (report.Count("Tabs").Created, report.Count("Tabs").Updated));
        Assert.Single(report.Warnings, w => w.Message.StartsWith("tabs.dock: HomePort can't read which tabs are docked", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal("https://app.portal.example.test", (await db.Tabs.SingleAsync(t => t.Id == 3, Cancel)).Url));
    }

    /// <summary>Also one whose app has to pair again after a repair.</summary>
    [Theory]
    [InlineData("""{"apps":{"3":APP}}""")]
    [InlineData("""{"apps":{},"pairAgain":{"3":{"name":"App","gated":false}}}""")]
    [InlineData("""{"Apps":{},"PairAgain":{"3":{"name":"App","gated":false}}}""")]
    [InlineData("""{"apps":{},"pairAgain":{"+3":{"name":"App","gated":false}}}""")]
    [InlineData("""{"APPS":{"03":APP}}""")]
    public async Task An_imported_tab_the_gate_or_dock_uses_now_stays_as_it_is(string docks)
    {
        docks = docks.Replace("APP}", System.Text.Json.JsonSerializer.Serialize(new HomePort.Web.Dock.DockApp(), System.Text.Json.JsonSerializerOptions.Web) + "}", StringComparison.Ordinal);
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            (await db.Tabs.SingleAsync(t => t.Id == 2, Cancel)).Url = "https://plex.portal.example.test";
            (await db.Tabs.SingleAsync(t => t.Id == 3, Cancel)).Url = "https://app.portal.example.test";
            db.GatedApps.Add(new GatedApp { Host = "plex.portal.example.test", BackendUrl = "http://192.0.2.1", TabId = 2 });
            db.Settings.Add(new SettingsSection { Name = "tabs.dock", Json = docks, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Contains(report.Warnings, w => w.Message.Contains("because the gate, Dock or another service uses them now: 'Plex', 'My App'", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
            Assert.Equal(["https://plex.portal.example.test", "https://app.portal.example.test"], await db.Tabs.Where(t => t.Id == 2 || t.Id == 3).OrderBy(t => t.Id).Select(t => t.Url).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task The_report_names_the_settings_cards_and_secrets_it_replaces_but_never_their_values()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await SetSecretAsync(factory, "homepage.plex.token", "own-token");
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "signin", Json = """{"rememberMeDays":14,"maxLoginAttempts":4}""", Updated = DateTime.UtcNow });
            db.HomepageItems.Add(new HomepageItem { Type = "plex", Enabled = false, Order = 1, RequiredGroupId = GroupLevels.Admin });
            await db.SaveChangesAsync(Cancel);
        });

        var first = await RunAsync(factory, organizr, apply: false);
        await RunAsync(factory, organizr, apply: true);
        var again = await RunAsync(factory, organizr, apply: false);

        var text = first.ToText();
        Assert.Contains("Settings replaced with Organizr's: signin (", text, StringComparison.Ordinal);
        Assert.Contains("rememberMeDays", text, StringComparison.Ordinal);
        Assert.Contains("Homepage cards changed to how Organizr has them (on or off, order, group): plex (on now).", text, StringComparison.Ordinal);
        Assert.Contains("Stored passwords and keys replaced with Organizr's: homepage.plex.token.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("own-token", text, StringComparison.Ordinal);
        Assert.DoesNotContain(again.Warnings, w => w.Message.Contains("replaced with", StringComparison.Ordinal) || w.Message.StartsWith("Homepage cards", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Clashing_names_get_the_next_free_number()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Id = 50, Name = "Plex" });
            db.Tabs.Add(new Tab { Id = 51, Name = "plex (2)" });
            db.Groups.Add(new Group { Id = 600, Name = "Family" });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            Assert.Equal("https://plex.example.test", (await db.Tabs.SingleAsync(t => t.Name == "Plex (3)", Cancel)).Url);
            Assert.Equal("Family (2)", (await db.Groups.SingleAsync(g => g.Id == 5, Cancel)).Name);
        });
        string[] taken = ["abcdef", "ABCD (2)"];
        Assert.Equal("abcd (3)", OrganizrImport.UniqueName("abcdef", 8, name => taken.Contains(name, StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Image_paths_that_climb_out_of_the_upload_folders_are_not_followed()
    {
        using var organizr = new OrganizrFixture();
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(organizr.WebRoot, "plugins", "images", "tabs"));
        File.WriteAllBytes(Path.Combine(organizr.WebRoot, "plugins", "images", "tabs", "plex.png"), [1]);
        var report = new ImportReport();
        var images = new ImageMapper(data.Path, organizr.WebRoot, [Path.Combine(organizr.WebRoot, "plugins", "images", "tabs", "plex.png")], report);

        Assert.Null(images.Map("data/userTabs/../../plugins/images/tabs/plex.png", "tab 'Sneaky'"));
        Assert.Null(images.Map("plugins/images/userAvatars/./abc123.png", "user 'Sneaky'"));
        Assert.Null(images.Map("data/userTabs/sub/myapp.png", "tab 'Nested'"));
        Assert.Equal("images/tabs/myapp.png", images.Map("data/userTabs/myapp.png", "tab 'Fine'"));

        Assert.Equal(1, images.PendingCopies);
        Assert.Equal(2, report.Warnings.Count(w => w.Message.Contains("isn't followed", StringComparison.Ordinal)));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("tab 'Nested'", StringComparison.Ordinal));
    }

    [Fact]
    public void The_database_snapshot_lives_in_its_own_private_folder_until_disposed()
    {
        using var organizr = new OrganizrFixture();
        using var data = new TempDirectory();
        var work = Path.Combine(data.Path, OrganizrImport.WorkFolderName);

        var snapshot = OrganizrSnapshot.Create(organizr.DatabasePath, work);
        var folder = Assert.Single(Directory.GetDirectories(work));
        Assert.True(File.Exists(Path.Combine(folder, "organizr.db")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(work));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }

        snapshot.Dispose();
        Assert.Empty(Directory.GetFileSystemEntries(work));
    }
    [Fact]
    public async Task A_username_with_an_accent_written_another_way_is_already_taken()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 60, Username = "Zo\u00eb", Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        // The first has the name of HomePort's own account, the third that of the second.
        organizr.Execute("INSERT INTO users (id, username, group_id) VALUES (40, 'zoe\u0308', 4), (41, 'Re\u0301mi', 4), (42, 'R\u00e9mi', 4)");

        for (var run = 0; run < 2; run++)
        {
            var report = await RunAsync(factory, organizr, apply: true);
            Assert.Equal(2, report.Count("Users").Skipped);
            Assert.Contains(report.Warnings, w => w.Message == "Skipped user 'zoe\u0308': HomePort account 60 already has that name, and stays as it is.");
            Assert.Contains(report.Warnings, w => w.Message.StartsWith("Skipped user 'R\u00e9mi': HomePort account ", StringComparison.Ordinal) && w.Message.EndsWith(" already has that name, and stays as it is.", StringComparison.Ordinal));
        }

        var names = await factory.QueryAsync(db => db.Users.Select(u => u.Username).ToListAsync(Cancel));
        Assert.Contains("Zo\u00eb", names);
        Assert.Contains("Re\u0301mi", names);
        Assert.DoesNotContain("zoe\u0308", names);
        Assert.DoesNotContain("R\u00e9mi", names);
    }

    [Fact]
    public async Task People_an_earlier_import_brought_over_with_such_names_are_still_updated()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("INSERT INTO users (id, username, group_id) VALUES (41, 'Re\u0301mi', 4), (42, 'Remi-2', 4)");
        await RunAsync(factory, organizr, apply: true);
        var second = await factory.QueryAsync(db => db.Users.Where(u => u.Username == "Remi-2").Select(u => u.Id).SingleAsync(Cancel));
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == second).ExecuteUpdateAsync(s => s.SetProperty(u => u.Username, "R\u00e9mi"), Cancel));
        organizr.Execute("UPDATE users SET username = 'R\u00e9mi', email = 'new@example.test' WHERE id = 42");

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(0, report.Count("Users").Skipped);
        Assert.Equal("new@example.test", await factory.QueryAsync(db => db.Users.Where(u => u.Id == second).Select(u => u.Email).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task Imported_people_can_share_an_address_that_only_differs_in_how_an_accent_is_written()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("INSERT INTO users (id, username, group_id, email) VALUES (41, 'one', 4, 're\u0301mi@example.test'), (42, 'two', 4, 'r\u00e9mi@example.test')");

        await RunAsync(factory, organizr, apply: true);

        var set = Assert.Single(await factory.QueryAsync(db => AccountLookup.WrittenDifferentlyAsync(db, Cancel)));
        Assert.Equal(["one", "two"], set.Select(user => user.Username));
    }

    [Fact]
    public async Task Usernames_differing_only_in_non_ascii_case_are_different_people()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 60, Username = "Änne", Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("INSERT INTO users (id, username, group_id) VALUES (4, 'änne', 4)");

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(0, report.Count("Users").Skipped);
        await factory.UpdateAsync(async db =>
        {
            Assert.Equal(1, await db.Users.CountAsync(u => u.Username == "änne", Cancel));
            Assert.Equal(2, await db.Users.CountAsync(u => u.Username == "Änne" || u.Username == "änne", Cancel));
        });
    }

    [Fact]
    public async Task Per_user_secrets_the_source_dropped_are_removed_on_reimport()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        organizr.Execute("UPDATE users SET plex_token = NULL, auth_service = 'internal' WHERE id = 2");

        await RunAsync(factory, organizr, apply: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Null(await secrets.GetAsync("users.2.plexToken", Cancel));
        Assert.Null(await secrets.GetAsync("users.2.totpSecret", Cancel));
    }

    [Fact]
    public async Task A_credential_gone_from_config_is_removed_unless_secrets_are_skipped()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        organizr.EditConfig("'ldapBindPassword' =>", "'ldapBindPasswordGone' =>");
        organizr.EditConfig("'sonarrToken' =>", "'sonarrTokenGone' =>");

        await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });
        Assert.Equal("fake-sonarr-token", await SecretAsync(factory, "homepage.sonarr.token"));

        await RunAsync(factory, organizr, apply: true);
        Assert.Null(await SecretAsync(factory, "homepage.sonarr.token"));
        // HomePort signs people in with this one.
        Assert.Equal(OrganizrFixture.BindPassword, await SecretAsync(factory, "ldap.bindPassword"));
    }

    [Fact]
    public async Task Widget_order_uses_each_left_out_order_key_s_own_default()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        // Now playing (8) and playlist (10) are left out, so their defaults still count.
        organizr.EditConfig("'homepageOrderplexrecent' => '3'", "'homepageOrderplexrecent' => '30'");

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db => Assert.Equal(8, (await db.HomepageItems.SingleAsync(i => i.Type == "plex", Cancel)).Order));
    }

    [Fact]
    public void Case_distinct_images_keep_distinct_files()
    {
        using var uploads = new TempDirectory();
        var upper = Path.Combine(Directory.CreateDirectory(Path.Combine(uploads.Path, "a")).FullName, "App.png");
        var lower = Path.Combine(Directory.CreateDirectory(Path.Combine(uploads.Path, "b")).FullName, "app.png");
        File.WriteAllBytes(upper, [1]);
        File.WriteAllBytes(lower, [2]);
        var images = new ImageMapper(uploads.Path, webRoot: null, [upper, lower], new ImportReport());

        Assert.Equal("images/tabs/App.png", images.Map("data/userTabs/App.png", "tab 'Upper'"));
        Assert.Equal("images/tabs/app-2.png", images.Map("data/userTabs/app.png", "tab 'Lower'"));
        Assert.Equal("images/tabs/App.png", images.Map("data/userTabs/App.png", "tab 'Upper again'"));
        Assert.Equal(2, images.PendingCopies);

        images.Stage(Directory.CreateDirectory(Path.Combine(uploads.Path, "staging")).FullName);
        Assert.False(Directory.Exists(Path.Combine(uploads.Path, "images")));
        images.MoveStagedIntoPlace();
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(uploads.Path, "images", "tabs", "app-2.png")));
    }

    [Fact]
    public void Symbolic_links_are_never_followed()
    {
        using var organizr = new OrganizrFixture();
        using var data = new TempDirectory();
        var linkedFolderTarget = Directory.CreateDirectory(Path.Combine(organizr.WebRoot, "data", "elsewhere")).FullName;
        File.WriteAllBytes(Path.Combine(linkedFolderTarget, "inside.png"), [1]);
        var avatars = Path.Combine(organizr.WebRoot, "plugins", "images", "userAvatars");
        Directory.Delete(avatars, recursive: true);
        try
        {
            File.CreateSymbolicLink(Path.Combine(organizr.WebRoot, "data", "userTabs", "evil.png"), organizr.ConfigPath);
            Directory.CreateSymbolicLink(avatars, linkedFolderTarget);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Creating symbolic links isn't permitted here: " + exception.Message);
        }

        var report = new ImportReport();
        var images = new ImageMapper(data.Path, organizr.WebRoot, [], report);

        Assert.Null(images.Map("data/userTabs/evil.png", "tab 'Evil'"));
        Assert.Null(images.Map("plugins/images/userAvatars/inside.png", "user 'Linked'"));
        Assert.Equal("images/tabs/myapp.png", images.Map("data/userTabs/myapp.png", "tab 'Fine'"));
        Assert.Equal(1, images.PendingCopies);
        Assert.Equal(2, report.Warnings.Count(w => w.Message.Contains("symbolic link", StringComparison.Ordinal)));
    }


    [Fact]
    public async Task New_categories_get_database_row_ids_next_to_unmatched_existing_ones()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        // Row id 1 is taken by a category Organizr doesn't have; Organizr's rows 1 and 2 used to be inserted with explicit ids.
        await factory.UpdateAsync(async db =>
        {
            db.Categories.Add(new Category { Id = 1, CategoryId = 10, Name = "Existing" });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(2, report.Count("Categories").Created);
        await factory.UpdateAsync(async db =>
            Assert.Equal([0, 3, 10], await db.Categories.OrderBy(c => c.CategoryId).Select(c => c.CategoryId).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task People_imported_from_another_organizr_install_are_kept()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            Assert.Equal("11111111-2222-3333-4444-555555555555", (await db.ExternalLogins.SingleAsync(l => l.UserId == 2 && l.Provider == OrganizrImport.ImportProvenanceProvider, Cancel)).Issuer);
            db.Sessions.Add(new Session { Id = "alice-session", UserId = 2, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.EditConfig("'uuid' => '11111111-2222-3333-4444-555555555555'", "'uuid' => '99999999-8888-7777-6666-555555555555'");
        organizr.Execute("UPDATE users SET username = 'dave', email = 'dave@example.test' WHERE id = 3");

        var report = await RunAsync(factory, organizr, apply: true);

        // Only the install's own record says who is who: the same name isn't proof, and neither is the same id.
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("Skipped user 'alice': HomePort account 2 already has that name", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == "alice-session" && !s.Revoked, Cancel));
            Assert.Equal("carol", (await db.Users.SingleAsync(u => u.Id == 3, Cancel)).Username);
            var dave = await db.Users.SingleAsync(u => u.Username == "dave", Cancel);
            Assert.Equal(("99999999-8888-7777-6666-555555555555", "3"),
                await db.ExternalLogins.Where(l => l.UserId == dave.Id).Select(l => new ValueTuple<string, string>(l.Issuer, l.Subject)).SingleAsync(Cancel));
        });
    }

    [Fact]
    public async Task Images_already_in_homeport_are_never_overwritten_and_reimports_keep_their_names()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var tabs = Directory.CreateDirectory(Path.Combine(factory.DataPath, "images", "tabs")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(tabs, "myapp.png"), [9, 9, 9], Cancel);

        var first = await RunAsync(factory, organizr, apply: true);
        var second = await RunAsync(factory, organizr, apply: true);

        Assert.Equal([9, 9, 9], await File.ReadAllBytesAsync(Path.Combine(tabs, "myapp.png"), Cancel));
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await File.ReadAllBytesAsync(Path.Combine(tabs, "myapp-2.png"), Cancel));
        Assert.Equal(["myapp-2.png", "myapp.png"], Directory.GetFiles(tabs).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains(first.Warnings, w => w.Message.Contains("HomePort already has a different images/tabs/myapp.png", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal("images/tabs/myapp-2.png", (await db.Tabs.SingleAsync(t => t.Id == 3, Cancel)).Image));
    }

    [Fact]
    public async Task A_failed_apply_leaves_the_image_folders_untouched()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        // Fails the last write before the commit, after the images were staged.
        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_import BEFORE INSERT ON AuditLog BEGIN SELECT RAISE(ABORT, 'forced failure'); END;", Cancel));

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(factory, organizr, apply: true));

        Assert.False(Directory.Exists(Path.Combine(factory.DataPath, "images")));
        Assert.Equal([OrganizrImport.LockFileName], Directory.GetFileSystemEntries(Path.Combine(factory.DataPath, OrganizrImport.WorkFolderName)).Select(Path.GetFileName));
        await factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Imported_avatars_show_in_the_portal_for_signed_in_users_only()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        User alice = null!;
        await factory.UpdateAsync(async db => alice = await db.Users.SingleAsync(u => u.Id == 2, Cancel));

        using var client = await factory.SignedInClientAsync(alice);
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var image = await client.GetAsync(new Uri("/images/avatars/abc123.png", UriKind.Relative), Cancel);
        using var anonymous = await factory.AnonymousClient().GetAsync(new Uri("/images/avatars/abc123.png", UriKind.Relative), Cancel);

        Assert.Contains("src=\"/images/avatars/abc123.png\"", html, StringComparison.Ordinal);
        Assert.Equal(System.Net.HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, anonymous.StatusCode);
    }

    [Fact]
    public async Task The_imported_settings_tab_opens_the_admin_area()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        User admin = null!;
        await factory.UpdateAsync(async db => admin = await db.Users.SingleAsync(u => u.Id == 1, Cancel));

        using var client = await factory.SignedInClientAsync(admin);
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Matches(new System.Text.RegularExpressions.Regex(
            "<a class=\"hp-tablink\" href=\"/admin\">(?:(?!</a>).)*<span class=\"hp-tablink-name\">Settings</span>",
            System.Text.RegularExpressions.RegexOptions.Singleline), html);
        Assert.Equal(HomePort.Web.Tabs.TabKind.Homepage, HomePort.Web.Tabs.PortalMenu.KindOf(TabType.Internal, OrganizrImport.InternalPages["api/v2/page/homepage"]));
        Assert.Equal(HomePort.Web.Tabs.TabKind.AdminSettings, HomePort.Web.Tabs.PortalMenu.KindOf(TabType.Internal, OrganizrImport.InternalPages["api/v2/page/settings"]));
        Assert.Equal(HomePort.Web.Tabs.TabKind.Bookmarks, HomePort.Web.Tabs.PortalMenu.KindOf(TabType.Internal, OrganizrImport.InternalPages["api/v2/plugins/bookmark/page"]));
    }

    [Fact]
    public async Task An_import_that_leaves_no_usable_admin_is_refused()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("UPDATE users SET group_id = 4 WHERE id = 1");

        var dryRun = await RunAsync(factory, organizr, apply: false);
        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));

        Assert.Contains(dryRun.Warnings, w => w.Message.StartsWith("Applying would fail: After this import no account in the Admin group could sign in", StringComparison.Ordinal));
        Assert.Contains("Admin group", error.Message, StringComparison.Ordinal);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Only_one_import_runs_at_a_time()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var folder = Directory.CreateDirectory(Path.Combine(factory.DataPath, OrganizrImport.WorkFolderName)).FullName;

        await using (new FileStream(Path.Combine(folder, OrganizrImport.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: false));
            Assert.Equal("Another import is running. Try again when it has finished.", error.Message);
        }

        Assert.True((await RunAsync(factory, organizr, apply: false)).Count("Users").Read > 0);
    }

    [Fact]
    public async Task Usernames_and_images_are_html_decoded()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("INSERT INTO users (id, username, group_id, image) VALUES (5, 'O&#039;Connor', 4, 'https://img.example.test/a?b=1&amp;c=2')");

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == 5, Cancel);
            Assert.Equal("O'Connor", user.Username);
            Assert.Equal("https://img.example.test/a?b=1&c=2", user.Image);
        });
    }

    [Fact]
    public void The_same_file_name_as_avatar_and_tab_image_goes_to_both_folders()
    {
        using var uploads = new TempDirectory();
        var file = Path.Combine(uploads.Path, "same.png");
        File.WriteAllBytes(file, [1]);
        var images = new ImageMapper(uploads.Path, webRoot: null, [file], new ImportReport());

        Assert.Equal("images/tabs/same.png", images.Map("data/userTabs/same.png", "tab 'A'"));
        Assert.Equal("images/avatars/same.png", images.Map("plugins/images/userAvatars/same.png", "user 'B'"));
        Assert.Equal(2, images.PendingCopies);
    }

    [Fact]
    public async Task An_admin_imported_with_external_ldap_signs_in_through_the_directory()
    {
        var directory = new FakeLdapGateway();
        directory.Accounts["admin"] = "Dir-pass-1";
        using var factory = new HomePortFactory { ConfigureServices = s => s.AddSingleton<HomePort.Web.Auth.LdapGateway>(directory) };
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");

        await RunAsync(factory, organizr, apply: true);
        using var viaDirectory = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "admin"), ("password", "Dir-pass-1"));
        using var wrong = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "admin"), ("password", "not-it"));

        Assert.Equal(System.Net.HttpStatusCode.OK, viaDirectory.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task An_admin_imported_with_both_signs_in_through_the_directory_or_the_imported_password()
    {
        var directory = new FakeLdapGateway();
        directory.Accounts["admin"] = "Dir-pass-1";
        using var factory = new HomePortFactory { ConfigureServices = s => s.AddSingleton<HomePort.Web.Auth.LdapGateway>(directory) };
        using var organizr = new OrganizrFixture();
        var localHash = "$2y$" + BCrypt.Net.BCrypt.HashPassword("Local-pass-1", 4)[4..];
        organizr.Execute($"UPDATE users SET password = '{localHash}' WHERE id = 1");

        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [1]);
        using var viaDirectory = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "admin"), ("password", "Dir-pass-1"));
        directory.Outage = HomePort.Web.Auth.LdapBindStatus.Unreachable;
        using var viaLocalHash = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "admin"), ("password", "Local-pass-1"));

        Assert.Equal(System.Net.HttpStatusCode.OK, viaDirectory.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, viaLocalHash.StatusCode);
    }

    [Fact]
    public async Task An_external_ldap_import_whose_directory_cant_be_used_is_refused()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'external'");
        organizr.EditConfig("'authBackendHost' => 'ldap://dc1.example.test, ldaps://dc2.example.test'", "'authBackendHost' => ''");

        // The admin keeps a password hash, but in "external" mode only the directory counts, and it has no servers.
        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));

        Assert.Contains("checked by the directory only", error.Message, StringComparison.Ordinal);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Organizrs_lock_screen_flag_doesnt_block_the_imported_account()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var hash = "$2y$" + BCrypt.Net.BCrypt.HashPassword("Dora-pass-1", 4)[4..];
        organizr.Execute($"INSERT INTO users (id, username, password, email, group_id, locked, auth_service) VALUES (5, 'dora', '{hash}', 'dora@example.test', 4, 1, 'internal')");
        // An admin whose only Organizr "lock" was an idle tab still counts as able to sign in.
        organizr.Execute("UPDATE users SET locked = 1 WHERE id = 1");

        var report = await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(db => db.Settings.Where(s => s.Name == "ldap").ExecuteDeleteAsync(Cancel));
        using var signIn = await SigninFixture.CompatLoginAsync(factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "dora"), ("password", "Dora-pass-1"));

        Assert.Contains(report.Warnings, w => w.Severity == ImportSeverity.Info && w.Message.StartsWith("3 user(s) had Organizr's lock screen on", StringComparison.Ordinal));
        Assert.Equal(System.Net.HttpStatusCode.OK, signIn.StatusCode);
        await factory.UpdateAsync(async db => Assert.False(await db.Users.AnyAsync(u => u.Locked, Cancel)));
    }

    [Fact]
    public async Task Re_importing_the_same_person_voids_their_pending_two_factor_challenge_but_keeps_their_sessions()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var hash = "$2y$" + BCrypt.Net.BCrypt.HashPassword("Alice-pass-1", 4)[4..];
        organizr.Execute($"UPDATE users SET password = '{hash}' WHERE id = 2");
        await RunAsync(factory, organizr, apply: true);
        // Keep this test away from a real directory; the fixture's alice signs in with her password and her TOTP secret.
        await factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == "ldap").ExecuteDeleteAsync(Cancel);
            db.Sessions.Add(new Session { Id = "alice-kept", UserId = 2, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(Cancel);
        });

        using var client = factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", "alice"), ("Password", "Alice-pass-1"));
        var html = await step1.Content.ReadAsStringAsync(Cancel);
        var pendingKey = System.Text.RegularExpressions.Regex.Match(html, "name=\"PendingKey\" value=\"([^\"]+)\"").Groups[1].Value;

        await RunAsync(factory, organizr, apply: true);
        var code = HomePort.Web.Auth.Totp.Code("FAKETOTPSECRET", HomePort.Web.Auth.Totp.StepAt(DateTimeOffset.UtcNow));
        using var step2 = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "signin-2fa", ("PendingKey", pendingKey), ("Code", code));

        Assert.NotEmpty(pendingKey);
        Assert.Contains("That took too long. Please sign in again.", await step2.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Null(SigninFixture.FindCookie(step2, HomePort.Web.Auth.AuthSetup.CookieName));
        await factory.UpdateAsync(async db => Assert.True(await db.Sessions.AnyAsync(s => s.Id == "alice-kept" && !s.Revoked, Cancel)));
    }

    [Fact]
    public async Task Re_importing_with_another_server_string_moves_each_users_one_directory_link()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [1, 2, 3]);
        organizr.EditConfig("'authBackendHost' => 'ldap://dc1.example.test, ldaps://dc2.example.test'", "'authBackendHost' => 'ldaps://dc-new.example.test'");

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var links = await db.ExternalLogins.Where(l => l.Provider == DirectoryIdentity.Provider).OrderBy(l => l.UserId).ToListAsync(Cancel);
            Assert.Equal([1, 2, 3], links.Select(l => l.UserId));
            Assert.All(links, l => Assert.Equal(DirectoryIdentity.Issuer(["ldaps://dc-new.example.test"], false, string.Empty), l.Issuer));
        });
    }

    [Fact]
    public async Task Re_importing_after_a_self_edit_keeps_the_persons_sessions_links_and_flags()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [3]);
        await factory.UpdateAsync(async db =>
        {
            // Carol edited her own email (no longer trusted for single sign-on) and an admin disabled her.
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            carol.Email = "carol.edited@example.test";
            carol.IdentifiersTrusted = false;
            carol.Disabled = true;
            db.Sessions.Add(new Session { Id = "carol-session", UserId = 3, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(Cancel);
        });

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("instead of", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            Assert.True(carol.Disabled);
            // Her own edit made her name and email untrusted; the re-import doesn't vouch for them again.
            Assert.False(carol.IdentifiersTrusted);
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == "carol-session", Cancel));
            Assert.Equal(2, await db.ExternalLogins.CountAsync(l => l.UserId == 3, Cancel));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Re_importing_recognises_a_renamed_account_by_its_provenance(bool renamedInHomePort)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [3]);
        await factory.UpdateAsync(async db =>
        {
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            carol.Disabled = true;
            if (renamedInHomePort)
            {
                carol.Username = "caroline";
            }

            db.Sessions.Add(new Session { Id = "carol-session", UserId = 3, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(Cancel);
        });
        if (!renamedInHomePort)
        {
            organizr.Execute("UPDATE users SET username = 'caroline' WHERE id = 3");
        }

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("instead of", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Message.StartsWith("Skipped user", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            Assert.Equal(renamedInHomePort ? "carol" : "caroline", carol.Username);
            Assert.True(carol.Disabled);
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == "carol-session" && !s.Revoked, Cancel));
            // One directory link, under the name Organizr has now.
            var link = await db.ExternalLogins.SingleAsync(l => l.UserId == 3 && l.Provider == DirectoryIdentity.Provider, Cancel);
            Assert.Equal(carol.Username, link.Subject);
        });
    }

    [Fact]
    public async Task Re_importing_never_relinks_an_account_an_admin_made_local()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [3]);
        await factory.UpdateAsync(async db =>
        {
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            carol.AuthSource = UserRules.LocalSource;
            carol.DirectorySignInDisabled = true;
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);
        await factory.UpdateAsync(async db =>
        {
            var carol = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            Assert.True(carol.DirectorySignInDisabled);
            Assert.Equal(UserRules.LocalSource, carol.AuthSource);
            Assert.False(await db.ExternalLogins.AnyAsync(l => l.UserId == 3 && l.Provider == DirectoryIdentity.Provider, Cancel));
        });
    }

    [Fact]
    public async Task Re_importing_an_auto_linked_account_leaves_it_an_imported_account()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        // What a first directory sign-in leaves behind: a link, without making the account a directory account.
        var issuer = DirectoryIdentity.Issuer(["ldap://dc1.example.test, ldaps://dc2.example.test"], false, string.Empty);
        await factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = "carol", UserId = 3, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);

        var carol = await factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == 3, Cancel));
        Assert.Equal(OrganizrImport.ImportedAuthSource, carol.AuthSource);
    }

    [Fact]
    public async Task Re_importing_after_a_rename_in_homeport_keeps_the_same_account_and_its_access()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        await SeedDirectoryLinksAsync(factory, [3]);
        var carol = await factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == 3, Cancel));
        using var client = await factory.SignedInClientAsync(carol);
        // While the directory manages user names they can't be changed in HomePort; with that off,
        (await CompatCalls.PutAsync(client, "/api/v2/users/3", new { username = "caroline" })).AssertError(HttpStatusCode.Conflict, "User name comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.");
        await factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, Cancel);
            ldap.Attributes.NotSynced = ["Username"];
            // Renaming yourself takes your password; with the directory off for sign-in it's HomePort's.
            ldap.Enabled = false;
            await store.SaveAsync(LdapSettings.Section, ldap, Cancel);
            var row = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            row.PasswordHash = LocalPasswords.Hash(row, "Carol-pass-1");
            await db.SaveChangesAsync(Cancel);
        });
        // Carol renames herself the way HomePort does it, which stops trusting her name for single sign-on.
        (await CompatCalls.PutAsync(client, "/api/v2/users/3", new { username = "caroline", current_password = "Carol-pass-1" })).AssertSuccess("User info updated");
        var links = await factory.QueryAsync(db => db.ExternalLogins.Where(l => l.UserId == 3).Select(l => l.Provider).OrderBy(p => p).ToListAsync(Cancel));

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("instead of", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var account = await db.Users.SingleAsync(u => u.Id == 3, Cancel);
            Assert.Equal("carol", account.Username);
            Assert.False(account.IdentifiersTrusted);
            Assert.True(await db.Sessions.AnyAsync(s => s.UserId == 3 && !s.Revoked, Cancel));
            Assert.Equal(links, await db.ExternalLogins.Where(l => l.UserId == 3).Select(l => l.Provider).OrderBy(p => p).ToListAsync(Cancel));
        });
    }

    [Fact]
    public async Task Re_importing_keeps_explicit_links_and_does_not_take_names_someone_else_holds()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var issuer = DirectoryIdentity.Issuer(["ldap://dc1.example.test, ldaps://dc2.example.test"], false, string.Empty);
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 50, Username = "carol-elsewhere", Created = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = "carol", UserId = 50, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        await RunAsync(factory, organizr, apply: true);
        var ids = new Dictionary<string, int>();
        await factory.UpdateAsync(async db => ids = await db.Users.ToDictionaryAsync(u => u.Username, u => u.Id, Cancel));
        await SeedDirectoryLinksAsync(factory, [ids["admin"], ids["alice"]]);
        var report = await RunAsync(factory, organizr, apply: true);

        Assert.DoesNotContain(report.Warnings, w => w.Message.StartsWith("User 'carol' isn't linked to the directory", StringComparison.Ordinal));
        await factory.UpdateAsync(async db =>
        {
            var links = await db.ExternalLogins.Where(l => l.Provider == DirectoryIdentity.Provider).OrderBy(l => l.UserId).Select(l => new { l.UserId, l.Subject }).ToListAsync(Cancel);
            Assert.Equal([(50, "carol"), (ids["admin"], "admin"), (ids["alice"], "alice")], links.Select(l => (l.UserId, l.Subject)));
            Assert.Equal(OrganizrImport.ImportedAuthSource, (await db.Users.SingleAsync(u => u.Username == "carol", Cancel)).AuthSource);
        });
    }

    [Theory]
    [InlineData("NULL")]
    [InlineData("'not-a-hash-homeport-can-check'")]
    public async Task An_admin_without_a_usable_password_doesnt_count(string password)
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute($"UPDATE users SET password = {password} WHERE id = 1");
        // Local passwords only: LDAP would otherwise make the admin usable.
        organizr.EditConfig("'authType' => 'both'", "'authType' => 'internal'");

        var error = await Assert.ThrowsAsync<ImportException>(() => RunAsync(factory, organizr, apply: true));

        Assert.Contains("no account in the Admin group could sign in", error.Message, StringComparison.Ordinal);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Sessions_an_earlier_import_carried_over_end_when_the_source_no_longer_has_them()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });
        await factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = "native-session", UserId = 2, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            await db.SaveChangesAsync(Cancel);
        });
        organizr.Execute("DELETE FROM tokens WHERE id = 1");

        var report = await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });

        Assert.Contains(report.Warnings, w => w.Message.StartsWith("1 session(s) carried over by an earlier import were ended", StringComparison.Ordinal));
        await factory.UpdateAsync(async db => Assert.Equal(["native-session"], await db.Sessions.Select(s => s.Id).ToListAsync(Cancel)));
        Assert.StartsWith(OrganizrImport.ImportedSessionPrefix, OrganizrImport.ImportedSessionId(OrganizrFixture.ImportedToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_imported_session_stays_revoked_through_later_imports()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var id = OrganizrImport.ImportedSessionId(OrganizrFixture.ImportedToken);
        await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });
        await factory.UpdateAsync(db => db.Sessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));

        await RunAsync(factory, organizr, apply: true);
        await RunAsync(factory, organizr, apply: true, new ImportOptions { IncludeSessions = true });

        await factory.UpdateAsync(async db => Assert.True((await db.Sessions.SingleAsync(s => s.Id == id, Cancel)).Revoked));
    }

    [Fact]
    public async Task Unmapped_secrets_that_are_emptied_or_removed_go_from_homeport_too()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await RunAsync(factory, organizr, apply: true);
        Assert.NotNull(await SecretAsync(factory, "unmapped.examplePluginToken"));
        organizr.EditConfig("'examplePluginToken' => 'fake-example-plugin-token'", "'examplePluginToken' => ''");
        organizr.EditConfig("'myPlugin' =>", "'myPluginGone' => 'x', 'notUsed' =>");

        await RunAsync(factory, organizr, apply: true, new ImportOptions { SkipSecrets = true });
        Assert.NotNull(await SecretAsync(factory, "unmapped.examplePluginToken"));

        await RunAsync(factory, organizr, apply: true);
        Assert.Null(await SecretAsync(factory, "unmapped.examplePluginToken"));
        Assert.Null(await SecretAsync(factory, "unmapped.myPlugin"));
    }

    [Fact]
    public async Task An_internal_tab_with_only_a_local_url_is_mapped_too()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("INSERT INTO tabs (id, \"order\", category_id, name, url, url_local, enabled, group_id, type) VALUES (6, 6, 0, 'Local home', '', 'api/v2/page/homepage', 1, 4, 0)");

        await RunAsync(factory, organizr, apply: true);

        await factory.UpdateAsync(async db =>
        {
            var tab = await db.Tabs.SingleAsync(t => t.Id == 6, Cancel);
            Assert.Equal(("/homepage", (string?)null, true), (tab.Url, tab.LocalUrl, tab.Enabled));
        });
    }

    [Fact]
    public async Task An_address_with_a_host_name_that_isnt_valid_is_left_out_or_imported_disabled()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.Execute("INSERT INTO tabs (id, \"order\", category_id, name, url, url_local, enabled, group_id, type) VALUES " +
            "(60, 6, 0, 'Odd', 'https://xn--ü.example/', '', 1, 4, 1), (61, 7, 0, 'Odd local', 'https://bücher.example/', 'https://xn--ü.example/', 1, 4, 1)");

        var report = await RunAsync(factory, organizr, apply: true);

        var tabs = await factory.QueryAsync(db => db.Tabs.AsNoTracking().Where(t => t.Name.StartsWith("Odd")).OrderBy(t => t.Name).ToListAsync(Cancel));
        Assert.Equal([("https://xn--ü.example/", null, false), ("https://bücher.example/", (string?)null, true)], tabs.Select(t => (t.Url, t.LocalUrl, t.Enabled)));
        Assert.Equal(2, report.Warnings.Count(w => w.Message.StartsWith("Tab 'Odd", StringComparison.Ordinal) && w.Message.Contains("isn't valid", StringComparison.Ordinal)));
    }

    [Fact]
    public void An_image_swapped_for_a_link_after_mapping_isnt_copied()
    {
        using var organizr = new OrganizrFixture();
        using var data = new TempDirectory();
        var report = new ImportReport();
        var images = new ImageMapper(data.Path, organizr.WebRoot, [], report);
        Assert.Equal("images/tabs/myapp.png", images.Map("data/userTabs/myapp.png", "tab 'Swapped'"));

        var file = Path.Combine(organizr.WebRoot, "data", "userTabs", "myapp.png");
        File.Delete(file);
        try
        {
            File.CreateSymbolicLink(file, organizr.ConfigPath);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("Creating symbolic links isn't permitted here: " + exception.Message);
        }

        var staging = Directory.CreateDirectory(Path.Combine(data.Path, "staging")).FullName;
        images.Stage(staging);
        images.MoveStagedIntoPlace();

        Assert.False(Directory.Exists(Path.Combine(data.Path, "images")));
        Assert.Contains(report.Warnings, w => w.Message.Contains("became a symbolic link", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ldaps_warns_that_homeport_checks_the_certificate_and_flags_servers_named_by_ip_address()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'ldap://dc1.example.test, ldaps://dc2.example.test'", "'ldaps://192.0.2.5:636, ldaps://dc2.example.test, [2001:db8::5]'");

        var report = await RunAsync(factory, organizr, apply: false);

        var ca = Assert.Single(report.Warnings, w => w.Message.StartsWith("ldap: the directory is reached over LDAPS or StartTLS", StringComparison.Ordinal));
        Assert.Contains("Upload CA certificate", ca.Message, StringComparison.Ordinal);
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: server 192.0.2.5 is an IP address", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: server [2001:db8::5] is an IP address", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Message.StartsWith("ldap: server dc2", StringComparison.Ordinal));

        // A plain bind gets the "without TLS" warning instead; nothing about certificates. LDAPS comes from the first
        // usable host only, as the directory client reads it, so a later ldaps:// entry doesn't make it one.
        organizr.EditConfig("'ldaps://192.0.2.5:636, ldaps://dc2.example.test, [2001:db8::5]'", "'ldap://dc1.example.test, ldaps://192.0.2.5'");
        report = await RunAsync(factory, organizr, apply: false);
        Assert.DoesNotContain(report.Warnings, w => w.Message.Contains("certificate", StringComparison.Ordinal) && w.Message.StartsWith("ldap:", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: passwords go to the directory without TLS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_addresses_the_server_calls_are_checked_for_the_loopback_including_the_mail_server()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        UseMailer(organizr, "https://portal.example.test");
        organizr.EditConfig("'PHPMAILER-smtpHost' => 'smtp.example.test'", "'PHPMAILER-smtpHost' => 'localhost'");
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            'jellyStatURL' => 'http://localhost:3000',
            'jellyStatInternalURL' => 'http://jellystat.example.test:3000',
            'rTorrentURL' => 'http://localhost:8080',
            'rTorrentURLOverride' => 'http://127.0.0.1:8000/RPC2',
            """);

        var report = await RunAsync(factory, organizr, apply: false);

        Assert.Equal(
            ["homepage.rtorrent: rTorrentURLOverride points at 127.0.0.1.", "mail: PHPMAILER-smtpHost points at localhost."],
            Loopback(report).Order(StringComparer.Ordinal));

        // Shown as an iframe, JellyStat is only ever opened by browsers.
        organizr.EditConfig("'jellyStatInternalURL' => 'http://jellystat.example.test:3000',", "'jellyStatInternalURL' => '', 'homepageJellyStatDisplayMode' => 'iframe',");
        report = await RunAsync(factory, organizr, apply: false);
        Assert.DoesNotContain(Loopback(report), m => m.StartsWith("homepage.jellystat", StringComparison.Ordinal));

        organizr.EditConfig("'homepageJellyStatDisplayMode' => 'iframe',", "'homepageJellyStatDisplayMode' => 'native',");
        report = await RunAsync(factory, organizr, apply: false);
        Assert.Contains("homepage.jellystat: jellyStatURL points at localhost.", Loopback(report));

        static IEnumerable<string> Loopback(ImportReport report) => report.Warnings
            .Where(w => w.Message.Contains("points at HomePort itself", StringComparison.Ordinal))
            .Select(w => w.Message[..(w.Message.IndexOf(" Inside", StringComparison.Ordinal))]);
    }

    [Fact]
    public async Task Loopback_warnings_follow_the_entries_each_client_uses_and_cover_health_check_items_and_ical_feeds()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            'tautulliURL' => 'http://tautulli.example.test:8181, http://localhost:8181',
            'sabnzbdURL' => 'http://127.0.0.1:8080, http://localhost:9090',
            'healthChecksURL' => 'http://hc1.example.test,http://hc2.example.test,http://hc3.example.test,http://hc4.example.test,http://hc5.example.test,http://localhost:8000',
            'HEALTHCHECKS-all-items' => '[{"name":"NAS","uuid":"synthetic-check","internalURL":"http://localhost:5000","externalURL":"https://nas.example.test"},{"name":"Off","uuid":"other-check","internalURL":"http://127.0.0.9","enabled":false},{"name":"Comma","uuid":"third-check","internalURL":"https://status.example.test/health,127.0.0.5"},{"name":"Broken","uuid":"not a check id","internalURL":"http://127.0.0.7"}]',
            'piholeURL' => 'http://pihole.example.test, http://127.0.0.3',
            'calendariCal' => 'https://calendar.example.test/private-feed-a.ics,webcal://localhost:5232/u/private-key-xyz.ics',
            """);

        var report = await RunAsync(factory, organizr, apply: false);

        // Tautulli and SABnzbd only call their first URL, HealthChecks its first five, Pi-hole every one. A health check
        // that's switched off or can't run isn't requested, and its address is one URL even with a comma in it.
        Assert.Equal(
            ["healthchecks: HEALTHCHECKS-all-items points at localhost.", "homepage.calendar.ical: calendariCal points at localhost.",
             "homepage.pihole: piholeURL points at 127.0.0.3.", "homepage.sabnzbd: sabnzbdURL points at 127.0.0.1."],
            Loopback(report).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("points at 127.0.0.7", report.ToText(), StringComparison.Ordinal);
        Assert.DoesNotContain("points at 127.0.0.5", report.ToText(), StringComparison.Ordinal);
        // Only the feed's host is named: the rest of an iCal address can be a private key.
        Assert.DoesNotContain("private-", report.ToText(), StringComparison.Ordinal);

        // Without secrets the feeds aren't imported, so they aren't checked either.
        report = await RunAsync(factory, organizr, apply: false, new ImportOptions { SkipSecrets = true });
        Assert.DoesNotContain(Loopback(report), m => m.StartsWith("homepage.calendar.ical", StringComparison.Ordinal));
        Assert.Contains("homepage.sabnzbd: sabnzbdURL points at 127.0.0.1.", Loopback(report));

        static IEnumerable<string> Loopback(ImportReport report) => report.Warnings
            .Where(w => w.Message.Contains("points at HomePort itself", StringComparison.Ordinal))
            .Select(w => w.Message[..(w.Message.IndexOf(" Inside", StringComparison.Ordinal))]);
    }

    [Fact]
    public async Task The_directory_tls_warning_reads_the_settings_the_import_leaves_including_kept_tls_options()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection
            {
                Name = "ldap",
                Json = new JsonObject { ["hosts"] = new JsonArray("ldap://dc1.example.test", "ldaps://dc2.example.test"), ["useStartTls"] = true }.ToJsonString(),
            });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("ldap.bindPassword", "synthetic-homeport-bind", Cancel);
        }

        // Organizr binds without TLS, but the stored bind password keeps HomePort's StartTLS: the directory is reached
        // over StartTLS after the import, so its CA matters and the plain-bind warning would be wrong.
        var report = await RunAsync(factory, organizr, apply: false, new ImportOptions { SkipSecrets = true });

        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: kept HomePort's saved", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Message.StartsWith("ldap: the directory is reached over LDAPS or StartTLS", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Warnings, w => w.Message.StartsWith("ldap: passwords go to the directory without TLS", StringComparison.Ordinal));

        // HomePort's own certificate check saved as off: only Windows can skip it, so only there is nothing left to upload.
        // On Linux (the container) OpenLDAP checks the certificate anyway, so the CA warning stays.
        await factory.UpdateAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Name == "ldap", Cancel);
            var json = JsonNode.Parse(row.Json)!.AsObject();
            // The page always saves both.
            (json["mode"], json["verifyCertificate"]) = ("internal", false);
            row.Json = json.ToJsonString();
            await db.SaveChangesAsync(Cancel);
        });
        report = await RunAsync(factory, organizr, apply: false, new ImportOptions { SkipSecrets = true });
        Assert.Equal(
            !OperatingSystem.IsWindows(),
            report.Warnings.Any(w => w.Message.StartsWith("ldap: the directory is reached over LDAPS or StartTLS", StringComparison.Ordinal)));
        // The import's rule is the directory client's.
        Assert.Equal(HomePort.Web.Auth.LdapGateway.CanSkipCertificateCheck, OrganizrImport.CertificateCheckCanBeSkipped);
    }

    [Fact]
    public async Task Imported_app_addresses_on_the_loopback_are_flagged_but_browser_links_are_not()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'sonarrURL' => 'http://sonarr.example.test'", """
            'sonarrURL' => 'http://sonarr.example.test, http://127.0.0.2:8989',
            'plexURL' => 'http://LocalHost:32400',
            'plexTabURL' => 'http://localhost:32400/web',
            'jellyfinURL' => 'http://[::1]:8096',
            'qBittorrentURL' => 'http://qbit.example.test:8080'
            """);

        var report = await RunAsync(factory, organizr, apply: false);

        var loopback = report.Warnings.Where(w => w.Message.Contains("points at HomePort itself", StringComparison.Ordinal)).Select(w => w.Message).ToList();
        Assert.Equal(3, loopback.Count);
        Assert.Contains(loopback, m => m.StartsWith("homepage.plex: plexURL points at localhost.", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loopback, m => m.StartsWith("homepage.sonarr: sonarrURL points at 127.0.0.2.", StringComparison.Ordinal));
        Assert.Contains(loopback, m => m.StartsWith("sso.jellyfin: jellyfinURL points at [::1].", StringComparison.Ordinal));
        Assert.All(loopback, m => Assert.Contains("enter it again after changing the address", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Organizr_settings_homeport_ignores_are_listed_when_they_were_on()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", """
            'title' => 'Test Portal',
            'blacklisted' => '192.0.2.66',
            'localIPList' => '',
            'authProxyEnabled' => true,
            'lockoutSystem' => 'true',
            'customCss' => 'body { color: red; }',
            'customJava' => '',
            'autoBackupCronEnabled' => false,
            """);

        var report = await RunAsync(factory, organizr, apply: false);

        var ignored = report.Warnings.Where(w => w.Message.StartsWith("Organizr had this on, and HomePort doesn't do it", StringComparison.Ordinal)).Select(w => w.Message).ToList();
        Assert.Equal(4, ignored.Count);
        Assert.Contains(ignored, m => m.Contains("(blacklisted)", StringComparison.Ordinal));
        Assert.Contains(ignored, m => m.Contains("(authProxyEnabled)", StringComparison.Ordinal));
        Assert.Contains(ignored, m => m.Contains("(lockoutSystem)", StringComparison.Ordinal));
        Assert.Contains(ignored, m => m.Contains("(customCss)", StringComparison.Ordinal));
        // The list only names keys HomePort really leaves alone.
        Assert.DoesNotContain(SettingsMap.Ignored.SelectMany(i => i.Keys), key => SettingsMap.Settings.Any(r => r.Key == key) || SettingsMap.FindSecret(key) is not null);
    }

    [Fact]
    public async Task Widget_counts_are_split_into_on_and_off()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", "'title' => 'Test Portal', 'homepageUnifiEnabled' => 'true', 'homepageSonarrEnabled' => false, 'homepageNzbgetEnabled' => '0',");

        var report = await RunAsync(factory, organizr, apply: false);

        Assert.Equal((2, 2), (report.Count(OrganizrImport.EnabledWidgets).Read, report.Count(OrganizrImport.EnabledWidgets).Created));
        Assert.Equal((2, 2), (report.Count(OrganizrImport.DisabledWidgets).Read, report.Count(OrganizrImport.DisabledWidgets).Created));
    }

    [Fact]
    public async Task Secrets_homeport_does_not_read_are_reported_as_kept_but_unused_and_an_admin_can_delete_them()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'title' => 'Test Portal',", "'title' => 'Test Portal', 'breezometerToken' => 'fake-breezometer-token', 'oidcAuthentikClientSecret' => 'fake-authentik-secret',");

        var report = await RunAsync(factory, organizr, apply: true);

        Assert.Equal(["unmapped.breezometerToken", "unmapped.examplePluginToken", "unmapped.myPlugin", "unmapped.oidcAuthentikClientSecret"], report.UnusedSecrets.Order(StringComparer.Ordinal));
        Assert.Contains("Secrets kept but unused by HomePort", report.ToText(), StringComparison.Ordinal);
        Assert.False(SecretsInUse.IsKeptButUnused("users.2.totpSecret"));

        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            Assert.Equal(report.UnusedSecrets.Order(StringComparer.Ordinal), await UnusedSecrets.ListAsync(db, Cancel));
            Assert.True(await UnusedSecrets.DeleteAsync(db, admin, TimeProvider.System, "unmapped.breezometerToken", Cancel));
            // Only kept-but-unused secrets can go this way, never one HomePort reads.
            Assert.False(await UnusedSecrets.DeleteAsync(db, admin, TimeProvider.System, "ldap.bindPassword", Cancel));
        }

        Assert.Null(await SecretAsync(factory, "unmapped.breezometerToken"));
        Assert.NotNull(await SecretAsync(factory, "ldap.bindPassword"));
        await factory.UpdateAsync(async db =>
        {
            var entry = await db.AuditLog.SingleAsync(e => e.Action == UnusedSecrets.DeleteAction, Cancel);
            Assert.Equal(("admin", "Unused secret 'unmapped.breezometerToken'"), (entry.Username, entry.Detail));
        });

        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("unused-secrets-admin", GroupLevels.Admin));
        var page = await client.GetStringAsync(new Uri("/admin/import", UriKind.Relative), Cancel);
        Assert.Contains("unmapped.oidcAuthentikClientSecret", page, StringComparison.Ordinal);
        Assert.DoesNotContain("unmapped.breezometerToken", page, StringComparison.Ordinal);
        Assert.DoesNotContain("ldap.bindPassword", page, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-", page, StringComparison.Ordinal);
    }

    private static async Task SeedDirectoryLinksAsync(HomePortFactory factory, IEnumerable<int> ids)
    {
        var issuer = DirectoryIdentity.Issuer(["ldap://dc1.example.test, ldaps://dc2.example.test"], false, string.Empty);
        await factory.UpdateAsync(async db =>
        {
            foreach (var id in ids)
            {
                var user = await db.Users.SingleAsync(u => u.Id == id, Cancel);
                if (!await db.ExternalLogins.AnyAsync(l => l.UserId == id && l.Provider == DirectoryIdentity.Provider, Cancel))
                {
                    db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = DirectoryIdentity.Subject(user.Username), UserId = id, Linked = DateTime.UtcNow });
                }
                user.AuthSource = DirectoryIdentity.Provider;
            }
            await db.SaveChangesAsync(Cancel);
        });
    }

    internal static async Task<ImportReport> RunAsync(HomePortFactory factory, OrganizrFixture organizr, bool apply, ImportOptions? options = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var importer = ImportRunner.Create(scope.ServiceProvider);
        return apply
            ? await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, options, Cancel)
            : await importer.DryRunAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, options, Cancel);
    }

    /// <summary>Applies as an Admin does who saw who gets into HomePort's own groups and ticked it.</summary>
    private static async Task<ImportReport> AgreeAndApplyAsync(HomePortFactory factory, OrganizrFixture organizr) =>
        await RunAsync(factory, organizr, apply: true, new ImportOptions { JoiningAgreed = (await RunAsync(factory, organizr, apply: false)).JoiningKey });

    private static async Task<string?> SecretAsync(HomePortFactory factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Cancel);
    }

    private static async Task<JsonObject> SectionAsync(HomePortFactory factory, string name)
    {
        JsonObject? section = null;
        await factory.UpdateAsync(async db =>
            section = JsonNode.Parse((await db.Settings.SingleAsync(s => s.Name == name, Cancel)).Json)!.AsObject());
        return section!;
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST.", true)]
    [InlineData("foo.localhost.", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::ffff:127.0.0.1]", true)]
    [InlineData("::1", true)]
    [InlineData("nas.example.test.", false)]
    [InlineData("192.0.2.10", false)]
    public void Loopback_names_are_recognised_with_or_without_a_trailing_dot(string host, bool loopback) =>
        Assert.Equal(loopback, OrganizrImport.IsLoopback(host));
}
