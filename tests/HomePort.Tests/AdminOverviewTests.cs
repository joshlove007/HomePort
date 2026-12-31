using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin.Audit;
using HomePort.Web.Homepage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace HomePort.Tests;

/// <summary>The admin Overview: a dashboard read from the database and memory only, trimmed for co-admins.</summary>
public sealed class AdminOverviewTests : IDisposable
{
    private readonly OutboundCalls _outbound = new();
    private readonly HomePortFactory _factory;

    public AdminOverviewTests()
    {
        _factory = new HomePortFactory
        {
            // Every HttpClient from IHttpClientFactory (widgets, single sign-on, pictures) goes through this.
            TestServices = services =>
            {
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = _outbound));
                services.AddSingleton(FlakyWidget.Catalog());
            },
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _outbound.Dispose();
    }

    [Fact]
    public async Task It_renders_without_calling_out_and_shows_setup_health_and_activity()
    {
        var admin = await _factory.AddUserAsync("overview-admin", GroupLevels.Admin);
        await SeedAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        var before = _outbound.Requests.Count;

        var html = await GetAsync(client);

        Assert.Equal(before, _outbound.Requests.Count);
        Assert.Contains("Finish setting up", html, StringComparison.Ordinal);
        Assert.Contains("Add your apps as tabs", html, StringComparison.Ordinal);
        Assert.Contains("1 tab in the menu.", html, StringComparison.Ordinal);
        Assert.Contains("The client secret for Synology expires on", html, StringComparison.Ordinal);
        Assert.Contains("Version", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Database</dt>", html, StringComparison.Ordinal);
        // app.css hides .hp-health, the menu's up or down dot, until a tab was checked.
        Assert.DoesNotContain("class=\"hp-health\"", html, StringComparison.Ordinal);
        Assert.Contains("Protect admins with two-factor sign-in", html, StringComparison.Ordinal);
        Assert.Contains("Bring in Organizr (optional)", html, StringComparison.Ordinal);
        Assert.Contains("Keep a backup", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/backups\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/import\"", html, StringComparison.Ordinal);
        Assert.Contains("bob added a tab", html, StringComparison.Ordinal);
        Assert.Contains("Failed sign-in (unknown account)", html, StringComparison.Ordinal);
        // Alerts are on out of the box, but no channel is.
        Assert.Contains("Send security alerts somewhere", html, StringComparison.Ordinal);
        Assert.Contains("<dt>Security alerts</dt>", html, StringComparison.Ordinal);
        Assert.Contains("Not delivering: turn on email, a webhook or ntfy", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admins_see_accounts_whose_names_only_differ_in_how_an_accent_is_written()
    {
        var admin = await _factory.AddUserAsync("overview-accents", GroupLevels.Admin);
        var coAdmin = await _factory.AddUserAsync("overview-accents-co", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);
        using var coClient = await _factory.SignedInClientAsync(coAdmin);
        Assert.DoesNotContain("<dt>Account names</dt>", await GetAsync(client), StringComparison.Ordinal);

        var one = await _factory.AddUserAsync("Re\u0301mi", GroupLevels.User);
        var two = await _factory.AddUserAsync("R\u00e9mi", GroupLevels.User);

        var html = System.Net.WebUtility.HtmlDecode(await GetAsync(client));
        Assert.Contains("<dt>Account names</dt>", html, StringComparison.Ordinal);
        Assert.Contains($"Re\u0301mi (user {one.Id}), R\u00e9mi (user {two.Id})", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Account names</dt>", await GetAsync(coClient), StringComparison.Ordinal);

        // The server's own language settings don't count.
        Assert.Equal(System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CultureInfo.DefaultThreadCurrentCulture);
    }

    [Theory]
    [InlineData(BackupSettings.Off, null, 48, false, "Turn on automatic backups, or make one now.")]
    [InlineData(BackupSettings.Off, 3, 48, true, "The last copy was made 3 days ago.")]
    [InlineData(BackupSettings.Off, 60, 48, false, "Turn on automatic backups, or make a new one.")]
    // Only just turned on.
    [InlineData(BackupSettings.Daily, null, 0, true, "Automatic, every day. The first copy is on its way.")]
    [InlineData(BackupSettings.Weekly, 60, 0, true, "Automatic, every week. The next copy is on its way.")]
    // Running.
    [InlineData(BackupSettings.Daily, 1, 48, true, "Automatic, every day. The last copy was made yesterday.")]
    [InlineData(BackupSettings.Weekly, 13, 48, true, null)]
    // On, but failing.
    [InlineData(BackupSettings.Daily, null, 2, false, "Automatic backups are on, but there's no copy yet. Check Backup & restore.")]
    [InlineData(BackupSettings.Daily, 3, 48, false, "Automatic backups are on, but the last copy is from 3 days ago. Check Backup & restore.")]
    [InlineData(BackupSettings.Weekly, 14, 48, false, null)]
    // The clock once ran ahead: a copy or saved settings from the future say nothing.
    [InlineData(BackupSettings.Off, -40, 48, false, "Turn on automatic backups, or make one now.")]
    [InlineData(BackupSettings.Daily, -40, 48, false, "Automatic backups are on, but there's no copy yet. Check Backup & restore.")]
    [InlineData(BackupSettings.Daily, 50, -960, false, null)]
    public async Task Keeping_a_backup_is_its_own_step_whether_or_not_Organizr_was_imported_or_hidden(string schedule, int? daysOld, int savedHoursAgo, bool done, string? hint)
    {
        var admin = await _factory.AddUserAsync("overview-backup", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, admin.GroupId, null);
        await _factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = "import.organizr" });
            await new SettingsStore(db, TimeProvider.System).SaveAsync(BackupSettings.Section, new BackupSettings { Schedule = schedule }, Ct);
            (await db.Settings.SingleAsync(section => section.Name == BackupSettings.Section, Ct)).Updated = DateTime.UtcNow.AddHours(-savedHoursAgo);
            await db.SaveChangesAsync(Ct);
            var folder = Directory.CreateDirectory(DatabaseBackups.Folder(db)).FullName;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                File.Delete(file);
            }

            if (daysOld is { } days)
            {
                // The second one made in the same second has a number.
                var stamp = DateTime.UtcNow.AddDays(-days).AddHours(-1).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                await File.WriteAllTextAsync(Path.Combine(folder, $"homeport-{stamp}-2.db"), "", Ct);
            }
        });

        var setup = await SetupAsync();
        Assert.True(setup.Single(step => step.Key == SetupChoices.Import) is { Done: true, Optional: true });
        Check(setup);
        Assert.Null(await _factory.QueryAsync(db => SetupChoices.SetAsync(db, caller, TimeProvider.System, SetupChoices.Import, hidden: true, Ct)));
        setup = await SetupAsync();
        Assert.DoesNotContain(setup, step => step.Key == SetupChoices.Import);
        Check(setup);

        void Check(IReadOnlyList<SetupStep> steps)
        {
            var step = steps.Single(step => step.Href == "/admin/backups");
            Assert.Equal((done, false, null), (step.Done, step.Optional, step.Key));
            Assert.EndsWith(hint ?? "", step.Hint, StringComparison.Ordinal);
        }

        async Task<IReadOnlyList<SetupStep>> SetupAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return (await AdminOverview.LoadAsync(scope.ServiceProvider, caller, withActivity: false, Ct)).Setup;
        }
    }

    [Fact]
    public async Task Co_admins_only_see_what_they_may_open()
    {
        var coAdmin = await _factory.AddUserAsync("overview-co", GroupLevels.CoAdmin);
        await SeedAsync();
        using var client = await _factory.SignedInClientAsync(coAdmin);

        var html = await GetAsync(client);

        Assert.Contains("Recent activity", html, StringComparison.Ordinal);
        Assert.Contains("Version", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/tabs\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Database</dt>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("two-factor sign-in", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Bring in Organizr", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep a backup", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/import\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Send security alerts somewhere", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dt>Security alerts</dt>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Activity_shows_the_latest_ten_in_words_with_secrets_masked()
    {
        var admin = await _factory.AddUserAsync("overview-activity", GroupLevels.Admin);
        var start = DateTime.UtcNow.AddHours(-4);
        await _factory.UpdateAsync(db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = start, Action = "tab.delete", Username = "oldest", Detail = "Tab 9" });
            for (var i = 1; i <= 9; i++)
            {
                // Further apart than a run of changes, so each is a line of its own.
                db.AuditLog.Add(new AuditEntry { Time = start.AddMinutes(i * 15), Action = "category.reorder", Username = i == 9 ? "token=abc123secretvalue" : "carol" });
            }

            db.AuditLog.Add(new AuditEntry { Time = start.AddMinutes(170), Action = "config.update", Username = "dave", Detail = "ldap password=hunter2hunter2" });
            return db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(admin);

        var html = await GetAsync(client);

        // Eleven entries: the oldest one drops off.
        Assert.Contains("carol reordered the categories", html, StringComparison.Ordinal);
        Assert.Contains("dave changed settings", html, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", html, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123secretvalue", html, StringComparison.Ordinal);
        Assert.DoesNotContain("oldest", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tab.create", "bob", "bob added a tab")]
    [InlineData("tab.reorder", "bob", "bob reordered the tabs")]
    [InlineData("homepage.plex.update", "bob", "bob changed the homepage plex settings")]
    [InlineData("bookmarks.settings", "bob", "bob changed the bookmarks settings")]
    [InlineData("signin.failed", null, "Failed sign-in (unknown account)")]
    [InlineData("audit.prune", null, "HomePort cleared old audit entries")]
    [InlineData("something.new", "bob", "bob did something.new")]
    [InlineData("database.backup", "bob", "bob made a backup")]
    [InlineData("signin.selfservice.update", "bob", "bob changed Recovery & sign-up")]
    [InlineData("apitoken.create", "bob", "bob made an API token")]
    [InlineData("apitoken.update", "bob", "bob changed an API token")]
    public void Audit_actions_read_as_sentences(string action, string? user, string expected) =>
        Assert.Equal(expected, ActivityText.Describe(action, user));

    [Fact]
    public void Everything_the_audit_log_has_words_for_reads_as_a_sentence_too()
    {
        string[] others =
        [
            "gate.addresses", "gate.app.trust", "gate.wildcard", "homepage.request.approve", "homepage.request.create", "homepage.request.delete", "homepage.request.deny",
            "mail.test", "mail.test.failed", "shuckstop.email-error", "signin.attributes", "signin.attributes-preview", "signin.oidc-refused", "tab.dock.check",
            "tab.dock.manifest", "tab.dock.pair", "tab.dock.remove", "tab.dock.start", "tab.dock.update", "tab.dots", "tab.framecheck", "user.attributes",
            "user.attributes-collision", "user.attributes-refused", "user.register",
        ];

        var codes = AuditText.KnownActions.Concat(others).Where(action => ActivityText.Describe(action, "bob").Contains(action, StringComparison.OrdinalIgnoreCase));

        Assert.Empty(codes);
    }

    [Fact]
    public void Activity_folds_a_persons_sign_ins_per_day_leaves_out_checks_and_keeps_changes_and_failures()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        var entries = new List<AuditEntry>
        {
            new() { Id = 20, Time = now.AddMinutes(-1), Action = "signin.ok", Username = "bob", Detail = "method=local ip=::1" },
            new() { Id = 19, Time = now.AddMinutes(-2), Action = "tab.framecheck", Username = "bob", Detail = "host app.example.test:443" },
            new() { Id = 18, Time = now.AddMinutes(-3), Action = "tab.create", Username = "bob", Detail = "Tab 4 'Sonarr'" },
            new() { Id = 17, Time = now.AddMinutes(-4), Action = "signin.failed", Detail = "ip=192.0.2.7" },
        };
        for (var i = 0; i < 8; i++)
        {
            entries.Add(new AuditEntry { Id = 10 - i, Time = now.AddHours(-1 - i), Action = "signin.ok", Username = "bob", Detail = "method=local ip=::1" });
        }

        entries.Add(new AuditEntry { Id = 1, Time = now.AddDays(-1), Action = "signin.ok", Username = "bob", Detail = "method=local ip=192.0.2.8" });

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now);

        Assert.Equal(["bob signed in 9 times today", "bob added a tab", "Failed sign-in (unknown account)", "bob signed in"], lines.Select(line => line.Text));
        Assert.Equal("Password · this computer", lines[0].Detail);
        Assert.Equal(now.AddMinutes(-1), lines[0].Time);
        Assert.True(lines[2].Failed);
        Assert.Equal("Password · from 192.0.2.8", lines[3].Detail);
    }

    [Fact]
    public void Sign_ins_a_different_way_on_the_same_day_are_not_folded_into_one_sentence()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 4, Time = now.AddMinutes(-1), Action = "signin.oidc", Username = "bob", Detail = "Signed in with entra" },
            new() { Id = 3, Time = now.AddMinutes(-2), Action = "signin.ok", Username = "bob", Detail = "method=local ip=::1" },
            new() { Id = 2, Time = now.AddMinutes(-3), Action = "signin.oidc", Username = "bob", Detail = "Signed in with entra" },
            new() { Id = 1, Time = now.AddMinutes(-4), Action = "signin.ok", Username = "bob", Detail = "method=ldap ip=::1" },
        ];

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now);

        Assert.Equal(["bob signed in with single sign-on 2 times today", "bob signed in", "bob signed in"], lines.Select(line => line.Text));
        Assert.Equal(["Microsoft", "Password · this computer", "Directory password · this computer"], lines.Select(line => line.Detail));
    }

    [Fact]
    public void A_run_of_changes_of_one_kind_is_one_line_naming_what_it_touched()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        string[] widgets = ["weather", "calendar", "customhtml01", "plex", "sonarr", "radarr", "pihole", "qbittorrent"];
        var entries = new List<AuditEntry>
        {
            new() { Id = 99, Time = now.AddMinutes(-1), Action = "user.update", Username = "critic", Detail = "User 7 'mallory': group 4 to 3" },
        };
        entries.AddRange(widgets.Select((type, i) => new AuditEntry
        {
            Id = 90 - i, Time = now.AddMinutes(-2 - i), Action = i == 3 ? "homepage.plex.update" : "homepage.update", Username = "critic",
            Detail = i == 3 ? "Plex settings" : $"Homepage widget '{type}': enabled True, group 4",
        }));
        // Three failed sign-ins for no account, nine minutes apart at most, and one more half an hour before them.
        entries.AddRange([
            new() { Id = 50, Time = now.AddMinutes(-12), Action = "signin.failed", Detail = "ip=::1" },
            new() { Id = 49, Time = now.AddMinutes(-20), Action = "signin.failed", Detail = "ip=::1" },
            new() { Id = 48, Time = now.AddMinutes(-29), Action = "signin.failed", Detail = "ip=::1" },
            new() { Id = 47, Time = now.AddMinutes(-60), Action = "signin.failed", Detail = "ip=192.0.2.7" },
            new() { Id = 46, Time = now.AddMinutes(-61), Action = "signin.failed", Username = "critic", Detail = "ip=::1" },
        ]);
        var titles = new Dictionary<string, string>
        {
            ["weather"] = "Weather & Air", ["calendar"] = "Calendar", ["customhtml01"] = "Custom HTML 1", ["sonarr"] = "Sonarr",
            ["radarr"] = "Radarr", ["pihole"] = "Pi-hole", ["qbittorrent"] = "qBittorrent",
        };
        var groups = new Dictionary<int, string> { [3] = "Power User", [4] = "User" };

        var lines = AdminOverview.ActivityLines(entries, groups, now, titles);

        Assert.Equal(
            ["critic changed a user", "critic changed 8 homepage widgets", "3 failed sign-ins (unknown account)", "Failed sign-in (unknown account)", "critic failed to sign in"],
            lines.Select(line => line.Text));
        Assert.Equal("User 'mallory': group: User → Power User", lines[0].Detail);
        Assert.Equal("Calendar, Custom HTML 1, Pi-hole +5", lines[1].Detail);
        Assert.Equal("this computer", lines[2].Detail);
        Assert.Equal(now.AddMinutes(-12), lines[2].Time);
        Assert.Equal([false, false, true, true, true], lines.Select(line => line.Failed));
    }

    [Fact]
    public void A_promotion_keeps_its_own_line_next_to_ordinary_changes()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 3, Time = now.AddMinutes(-1), Action = "user.update", Username = "critic", Detail = "User 3 'mallory': email" },
            new() { Id = 2, Time = now.AddMinutes(-2), Action = "user.update", Username = "critic", Detail = "User 2 'alice': group 4 to 0" },
            new() { Id = 1, Time = now.AddMinutes(-3), Action = "user.update", Username = "critic", Detail = "User 4 'bob': email" },
        ];
        var groups = new Dictionary<int, string> { [0] = "Admin", [4] = "User" };

        var lines = AdminOverview.ActivityLines(entries, groups, now);

        Assert.Equal(["critic changed 2 users", "critic changed a user"], lines.Select(line => line.Text));
        Assert.Equal(["bob, mallory", "User 'alice': group: User → Admin"], lines.Select(line => line.Detail));
    }

    [Fact]
    public void A_gate_import_is_one_line_in_words_with_its_apps_folded_in()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 6, Time = now.AddSeconds(-1), Action = "gate.import", Username = "critic", Detail = "Imported gate rules: 3 added, 0 updated, 0 unchanged, LAN networks replaced" },
            new() { Id = 5, Time = now.AddSeconds(-1), Action = "gate.app.create", Username = "critic", Detail = "Gated app 3 'c.example.com'" },
            new() { Id = 4, Time = now.AddSeconds(-1), Action = "gate.app.create", Username = "critic", Detail = "Gated app 2 'b.example.com'" },
            new() { Id = 3, Time = now.AddSeconds(-2), Action = "gate.app.create", Username = "critic", Detail = "Gated app 1 'a.example.com'" },
            // Added by hand before the import: not part of it.
            new() { Id = 2, Time = now.AddMinutes(-5), Action = "gate.app.create", Username = "critic", Detail = "Gated app 9 'z.example.com'" },
        ];

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now);

        Assert.Equal(["critic imported gate rules", "critic added a gated app"], lines.Select(line => line.Text));
        Assert.Equal(["3 apps added, LAN networks replaced", "Gated app 'z.example.com'"], lines.Select(line => line.Detail));
    }

    [Theory]
    [InlineData("user.update", "User 2 'alice': group 4 to 0", true)]
    [InlineData("user.update", "User 2 'alice': locked", true)]
    [InlineData("user.update", "User 2 'alice': email, password", true)]
    [InlineData("user.2fa.off", "User 2 'alice'", true)]
    [InlineData("group.update", "Group 5 'Family'", true)]
    [InlineData("oidc.lastAdminKept", "kept", true)]
    [InlineData("sso.plex.update", "Plex sign-on", true)]
    [InlineData("gate.app.update", "Gated app 3 'a.test': mode", true)]
    [InlineData("signin.background", "uploaded", true)]
    [InlineData("config.update", "Bookmarks plugin: enabled True", true)]
    [InlineData("homepage.update", "Pi-hole settings and password", true)]
    [InlineData("homepage.update", "Sonarr settings and API key", true)]
    [InlineData("user.update", "User 2 'alice': email", false)]
    [InlineData("homepage.update", "Homepage widget 'plex': enabled True, group 4", false)]
    [InlineData("tab.update", "Tab 3 'Plex': url", false)]
    [InlineData("signin.failed", "ip=::1", false)]
    // New accounts: the group they start in decides; one that doesn't say stands alone.
    [InlineData("user.create", "User 5 'root'; in group 0", true)]
    [InlineData("user.create", "User 5 'deputy'; in group 1", true)]
    [InlineData("user.create", "User 5 'bob': display name; in group 4", false)]
    [InlineData("user.create", "User 5 'bob'", true)]
    [InlineData("user.create", "from the LDAP directory at sign-in", true)]
    [InlineData("user.create", "User 1 'critic': Admin (created by the admin command)", true)]
    [InlineData("invite.redeem", "User 6 'kid' created with invite 3 (1 of 1 used); in group 4; ip=::1", false)]
    [InlineData("invite.redeem", "User 6 'kid' created with invite 3 (1 of 1 used); ip=::1", true)]
    // Secrets by the names the audit writers really use (TautulliAdmin, MediaServerAdmin, PlexAdmin, ConfigUpdate, ...).
    [InlineData("homepage.tautulli.update", "Tautulli settings: url, apiKey", true)]
    [InlineData("homepage.jellyfin.update", "Jellyfin settings: apiKey", true)]
    [InlineData("homepage.plex.update", "Plex settings: token", true)]
    [InlineData("homepage.update", "Healthchecks settings and API key", true)]
    [InlineData("homepage.update", "Trakt settings and client secret", true)]
    [InlineData("homepage.update", "Ombi settings: client_secret, api_key", true)]
    [InlineData("homepage.update", "Directory: bindPassword", true)]
    [InlineData("homepage.update", "Pi-hole: piholeToken", true)]
    [InlineData("homepage.update", "Gate: useCustomCertificate", true)]
    [InlineData("homepage.update", "Sonarr settings: url", false)]
    [InlineData("tab.update", "Tab 3 'Keycloak': url", false)]
    [InlineData("tab.update", "Tab 3 'Monkey Island': url", false)]
    public void Access_sign_in_and_secret_changes_never_fold(string action, string detail, bool alone) =>
        Assert.Equal(alone, ActivityText.StandsAlone(action, detail));

    [Fact]
    public void A_renamed_thing_counts_once_under_its_newest_name()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 3, Time = now.AddMinutes(-1), Action = "tab.update", Username = "bob", Detail = "Tab 4 'TV': name" },
            new() { Id = 2, Time = now.AddMinutes(-2), Action = "tab.update", Username = "bob", Detail = "Tab 4 'Sonarr': url" },
            new() { Id = 1, Time = now.AddMinutes(-3), Action = "tab.update", Username = "bob", Detail = "Tab 9 'Sonarr': url" },
        ];

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now);

        // Tab 4 (once Sonarr, now TV) and another tab that happens to be called Sonarr: two tabs.
        Assert.Equal("bob changed 2 tabs", Assert.Single(lines).Text);
        Assert.Equal("Sonarr, TV", lines[0].Detail);
    }

    [Fact]
    public void The_same_thing_changed_again_and_again_says_how_often()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 3, Time = now.AddMinutes(-1), Action = "tab.update", Username = "bob", Detail = "Tab 4 'Sonarr': url" },
            new() { Id = 2, Time = now.AddMinutes(-2), Action = "tab.update", Username = "bob", Detail = "Tab 4 'Sonarr': name" },
            new() { Id = 1, Time = now.AddMinutes(-3), Action = "tab.update", Username = "alice", Detail = "Tab 4 'Sonarr': name" },
        ];

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now);

        Assert.Equal(["bob changed a tab 2 times", "alice changed a tab"], lines.Select(line => line.Text));
        Assert.Equal(["Sonarr", "Tab 'Sonarr': name"], lines.Select(line => line.Detail));
    }

    [Theory]
    [InlineData("user.update", 2, 1, "bob changed a user 2 times")]
    [InlineData("user.create", 1, 1, "bob added a user 1 time")]
    [InlineData("invite.create", 2, 1, "bob added an invite 2 times")]
    [InlineData("category.delete", 3, 1, "bob deleted a category 3 times")]
    [InlineData("apitoken.create", 3, 3, "bob added 3 API tokens")]
    public void Folded_changes_use_the_article_the_noun_needs(string family, int total, int things, string expected) =>
        Assert.Equal(expected, ActivityText.DescribeMany(family, "bob", total, things));

    [Theory]
    [InlineData("invite.delete", "bob deleted an invite")]
    [InlineData("user.create", "bob added a user")]
    [InlineData("unifi.update", "bob changed a unifi")]
    [InlineData("uptime.create", "bob added an uptime")]
    public void Single_changes_use_the_article_the_noun_needs(string action, string expected) =>
        Assert.Equal(expected, ActivityText.Describe(action, "bob"));

    [Fact]
    public void A_widget_switched_and_set_up_on_its_own_page_counts_once()
    {
        var now = new DateTime(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Id = 4, Time = now.AddMinutes(-1), Action = "homepage.plex.update", Username = "bob", Detail = "Plex settings: url" },
            new() { Id = 3, Time = now.AddMinutes(-2), Action = "homepage.update", Username = "bob", Detail = "Homepage widget 'plex': enabled True, group 4" },
            new() { Id = 2, Time = now.AddMinutes(-3), Action = "homepage.update", Username = "bob", Detail = "Ombi settings" },
            new() { Id = 1, Time = now.AddMinutes(-4), Action = "homepage.update", Username = "bob", Detail = "Homepage widget 'ombi': enabled False, group 4" },
        ];
        var titles = new Dictionary<string, string> { ["plex"] = "Plex", ["ombi"] = "Ombi requests" };

        var lines = AdminOverview.ActivityLines(entries, new Dictionary<int, string>(), now, titles);

        Assert.Equal("bob changed 2 homepage widgets", Assert.Single(lines).Text);
        Assert.Equal("Ombi, Plex", lines[0].Detail);
    }

    [Fact]
    public void A_widget_is_failing_until_it_loads_again()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var health = new WidgetHealth(clock);

        health.Loaded("plex", ok: true, "print");
        clock.Advance(TimeSpan.FromMinutes(1));
        health.Loaded("plex", ok: false, "print");
        Assert.True(health.Snapshot()["plex"].Failing);

        clock.Advance(TimeSpan.FromMinutes(1));
        health.Loaded("plex", ok: true, "print");
        Assert.False(health.Snapshot()["plex"].Failing);
        Assert.Equal(1, health.Snapshot()["plex"].Failures);
    }

    [Fact]
    public async Task Parallel_answers_in_one_watched_load_set_its_flag_without_touching_the_request_items()
    {
        var http = new DefaultHttpContext();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var flag = UpstreamReads.Watch(http);
        var itemsBefore = http.Items.ToList();
        using var client = new HttpClient(new UpstreamReads.Mark(accessor) { InnerHandler = new SlowAnswers() });

        var responses = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => client.GetAsync(new Uri($"http://app.example.test/{i}"), Ct)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.True(flag.Seen);
        Assert.Equal(itemsBefore, http.Items.ToList());
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Other_requests_are_left_alone()
    {
        var http = new DefaultHttpContext();
        using var client = new HttpClient(new UpstreamReads.Mark(new HttpContextAccessor { HttpContext = http }) { InnerHandler = new SlowAnswers() });

        using var response = await client.GetAsync(new Uri("http://idp.example.test/.well-known/openid-configuration"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(http.Items);
    }

    [Fact]
    public async Task A_widget_that_fans_out_counts_one_good_load()
    {
        var admin = await _factory.AddUserAsync("overview-fan-out", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        FlakyWidget.Down = false;

        (await CompatCalls.GetAsync(client, FlakyWidget.QueuePath)).AssertSuccess(null);

        var loads = _factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId];
        Assert.NotNull(loads.LastSuccess);
        Assert.False(loads.Failing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_from_an_address_replaced_while_it_was_asked_says_nothing_about_the_new_one(bool card)
    {
        var admin = await _factory.AddUserAsync($"overview-late-{card}", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        (FlakyWidget.Down, FlakyWidget.CardFails) = (false, card);
        FlakyWidget.During = () => _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
            "homepage." + FlakyWidget.TypeId, new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["url"] = $"http://{Guid.NewGuid():N}.example.test" }, Ct));
        try
        {
            async Task LoadAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(card ? HomepageEndpoints.DataPath + FlakyWidget.TypeId : FlakyWidget.QueuePath, UriKind.Relative));
                request.Headers.Add(HomepageEndpoints.RequestHeader, "1");
                using var response = await client.SendAsync(request, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            async Task<bool?> FailingAsync() => _factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId]
                .FailingWith(await _factory.QueryAsync(db => _factory.Services.GetRequiredService<WidgetPrints>().ReadAsync(db, FlakyWidget.TypeId, Ct)));

            await LoadAsync();
            Assert.Null(FlakyWidget.During);
            Assert.Null(await FailingAsync());

            await LoadAsync();
            Assert.Equal(card, await FailingAsync());
        }
        finally
        {
            (FlakyWidget.During, FlakyWidget.CardFails) = (null, false);
        }
    }

    [Fact]
    public void The_latest_outcome_wins_even_in_the_same_instant()
    {
        var health = new WidgetHealth(new ManualClock(DateTimeOffset.UtcNow));

        health.Loaded("plex", ok: false, "print");
        health.Loaded("plex", ok: true, "print");
        Assert.False(health.Snapshot()["plex"].Failing);

        health.Loaded("plex", ok: false, "print");
        Assert.True(health.Snapshot()["plex"].Failing);
    }

    [Fact]
    public void Only_data_reads_count_decided_by_the_route_not_its_parameters()
    {
        var routes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        RouteEndpoint Route(string pattern) => routes.First(route => route.RoutePattern.RawText == pattern);

        Assert.True(HomepageEndpoints.IsDataLoad("GET", Route("/api/v2/homepage/healthchecks/{tags}")));
        Assert.True(HomepageEndpoints.IsDataLoad("GET", Route("/api/v2/homepage/plex/recent")));
        Assert.False(HomepageEndpoints.IsDataLoad("GET", Route("/api/v2/homepage/tautulli/names")));
        Assert.False(HomepageEndpoints.IsDataLoad("GET", Route(FlakyWidget.SearchPath)));
        Assert.False(HomepageEndpoints.IsDataLoad("POST", Route("/api/v2/test/pihole")));
    }

    [Fact]
    public async Task A_card_that_only_greets_is_not_a_load()
    {
        var user = await _factory.AddUserAsync("overview-widget", GroupLevels.User);
        await _factory.UpdateAsync(db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            return db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(user);

        using var response = await client.GetHomepageDataAsync(new Uri("/homepage/data/welcome", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot().ContainsKey("welcome"));
    }

    [Fact]
    public async Task A_failed_connection_test_search_or_action_does_not_mark_the_widget_as_not_loading()
    {
        var admin = await _factory.AddUserAsync("overview-flaky-test", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        FlakyWidget.Down = false;
        (await CompatCalls.GetAsync(client, FlakyWidget.QueuePath)).AssertSuccess(null);

        using (var test = await client.PostAsync(new Uri(FlakyWidget.TestPath, UriKind.Relative), null, Ct))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, test.StatusCode);
        }

        using (var search = await client.GetAsync(new Uri(FlakyWidget.SearchPath, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.BadGateway, search.StatusCode);
        }

        var loads = _factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId];
        Assert.False(loads.Failing);
        Assert.Equal(0, loads.Failures);
        var html = await GetAsync(client);
        Assert.Contains("1 on, loading fine", html, StringComparison.Ordinal);
        Assert.DoesNotContain("isn't loading", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_compat_data_failure_shows_until_the_next_good_load()
    {
        var admin = await _factory.AddUserAsync("overview-flaky-data", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);

        FlakyWidget.Down = true;
        using (var failed = await client.GetAsync(new Uri(FlakyWidget.QueuePath, UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.Contains("Test flaky isn't loading", await GetAsync(client), StringComparison.Ordinal);

        FlakyWidget.Down = false;
        (await CompatCalls.GetAsync(client, FlakyWidget.QueuePath)).AssertSuccess(null);

        var html = await GetAsync(client);
        Assert.DoesNotContain("isn't loading", html, StringComparison.Ordinal);
        Assert.Contains("1 on, loading fine", html, StringComparison.Ordinal);
        Assert.False(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId].Failing);
    }

    [Fact]
    public async Task A_card_load_that_reads_nothing_does_not_clear_a_failure()
    {
        var admin = await _factory.AddUserAsync("overview-flaky-card", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        FlakyWidget.Down = true;
        using (await client.GetAsync(new Uri(FlakyWidget.QueuePath, UriKind.Relative), Ct))
        {
        }

        using var card = await client.GetHomepageDataAsync(new Uri("/homepage/data/" + FlakyWidget.TypeId, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.True(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId].Failing);
        FlakyWidget.Down = false;
    }

    [Fact]
    public async Task A_route_parameter_named_test_is_still_a_data_read()
    {
        var admin = await _factory.AddUserAsync("overview-flaky-tags", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        FlakyWidget.Down = true;

        using (var failed = await client.GetAsync(new Uri("/api/v2/homepage/test-flaky/tags/test", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.True(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId].Failing);
        FlakyWidget.Down = false;
        (await CompatCalls.GetAsync(client, "/api/v2/homepage/test-flaky/tags/search")).AssertSuccess(null);
        Assert.False(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId].Failing);
    }

    [Fact]
    public async Task A_card_or_region_answering_with_a_failure_is_a_failed_load()
    {
        var admin = await _factory.AddUserAsync("overview-flaky-failure", GroupLevels.Admin);
        await EnableFlakyAsync();
        using var client = await _factory.SignedInClientAsync(admin);
        (await CompatCalls.GetAsync(client, FlakyWidget.QueuePath)).AssertSuccess(null);
        Assert.False(_factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId].Failing);

        FlakyWidget.CardFails = true;
        try
        {
            // The card read its app (a 503 here) and answered 200 with a failure: that's an outage, not a success.
            using var card = await client.GetHomepageDataAsync(new Uri("/homepage/data/" + FlakyWidget.TypeId, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, card.StatusCode);
            Assert.Contains("\"failure\":\"unavailable\"", await card.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.Equal((true, 1), Loads());
        }
        finally
        {
            FlakyWidget.CardFails = false;
        }

        (await CompatCalls.GetAsync(client, FlakyWidget.QueuePath)).AssertSuccess(null);
        using var region = await client.GetHomepageDataAsync(new Uri(FlakyWidget.RegionPath, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, region.StatusCode);
        Assert.Equal((true, 2), Loads());
        Assert.Contains("Test flaky isn't loading", await GetAsync(client), StringComparison.Ordinal);

        (bool Failing, int Failures) Loads()
        {
            var loads = _factory.Services.GetRequiredService<WidgetHealth>().Snapshot()[FlakyWidget.TypeId];
            return (loads.Failing, loads.Failures);
        }
    }

    private Task EnableFlakyAsync() => _factory.UpdateAsync(db =>
    {
        db.HomepageItems.Add(new HomepageItem { Type = FlakyWidget.TypeId, Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
        db.Tabs.Add(new Tab { Name = "Homepage", Url = "/homepage", Type = TabType.Internal, Enabled = true });
        return db.SaveChangesAsync(Ct);
    });

    // A tab, a widget pointing at an app, and a single sign-on secret about to expire.
    private Task SeedAsync() => _factory.UpdateAsync(async db =>
    {
        db.Tabs.Add(new Tab { Name = "Media", Url = "https://media.example.test", Type = TabType.Iframe, Enabled = true });
        db.Tabs.Add(new Tab { Name = "Old", Url = "https://old.example.test", Type = TabType.Iframe, Enabled = false });
        db.HomepageItems.Add(new HomepageItem { Type = "plex", Enabled = true, Order = 1, SettingsJson = "{\"url\":\"http://192.0.2.10:32400\"}" });
        db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow.AddMinutes(-5), Action = "tab.create", Username = "bob", Detail = "Tab 1 'Media'" });
        db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow.AddMinutes(-4), Action = "signin.failed" });
        await db.SaveChangesAsync(Ct);
        var settings = new SettingsStore(db, TimeProvider.System);
        await settings.SaveAsync("oidc", new Dictionary<string, object> { ["enabled"] = true }, Ct);
        await settings.SaveAsync("oidc.synology", new Dictionary<string, object>
        {
            ["enabled"] = true,
            ["clientSecretExpires"] = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        }, Ct);
    });

    private static async Task<string> GetAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Text as a person reads it ("isn't", not "isn&#x27;t").
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A widget with a compat data read that fails while <see cref="Down"/>, and a test and a search that always fail.</summary>
    [HomepageWidget(TypeId, "Test flaky")]
    internal sealed class FlakyWidget : HomepageWidgetComponent
    {
        public const string TypeId = "test-flaky";
        public const string QueuePath = "/api/v2/homepage/test-flaky/queue";
        public const string TestPath = "/api/v2/test/test-flaky";
        public const string SearchPath = "/homepage/test-flaky/search";

        public static volatile bool Down;

        /// <summary>The card asks "the app" and answers 200 with a <c>failure</c>, as UniFi does when its controller answers 500.</summary>
        public static volatile bool CardFails;

        /// <summary>Runs while "the app" is answering, once.</summary>
        public static Func<Task>? During { get; set; }

        private static Task RunDuringAsync()
        {
            var during = During;
            During = null;
            return during?.Invoke() ?? Task.CompletedTask;
        }

        public const string RegionPath = "/homepage/test-flaky/region";

        // Like Jellyfin's card: its regions load separately, so the card's own load reads nothing.
        public override async Task<object?> LoadAsync(HomepageWidgetContext context)
        {
            if (!CardFails)
            {
                return new { };
            }

            using var response = await context.Services.GetRequiredService<IHttpClientFactory>().CreateClient(TypeId)
                .GetAsync(new Uri("http://flaky.example.test/health"), context.Aborted);
            await RunDuringAsync();
            return new { problem = "Not ready.", failure = HomepageCardFailure.Unavailable };
        }

        public override void MapEndpoints(IEndpointRouteBuilder app)
        {
            app.MapGet(SearchPath, IResult () => throw new HttpRequestException("down")).WithWidgetErrors(TypeId);
            app.MapGet(RegionPath, async (HttpContext http) => (await HomepageGate.CheckCompatAsync(http, TypeId)).Failure?.ToCompatResult() ?? Results.Json(new { items = Array.Empty<int>(), failure = HomepageCardFailure.Credentials })).WithWidgetErrors(TypeId);
        }

        public override void MapCompat(RouteGroupBuilder api)
        {
            api.MapGet("/homepage/test-flaky/queue", (HttpContext http, IHttpClientFactory clients) => ReadAsync(http, clients)).WithWidgetErrors(TypeId);
            api.MapGet("/homepage/test-flaky/tags/{tag}", (HttpContext http, IHttpClientFactory clients, string tag) => ReadAsync(http, clients)).WithWidgetErrors(TypeId);
            api.MapPost("/test/test-flaky", IResult () => throw new HttpRequestException("down")).WithWidgetErrors(TypeId);
        }

        // Asks "the app" (the test's outbound handler) like a real widget, many calls at once as Plex and the media
        // servers do, then fails while Down.
        private static async Task<IResult> ReadAsync(HttpContext http, IHttpClientFactory clients)
        {
            var (_, refused) = await HomepageGate.CheckCompatAsync(http, TypeId);
            if (refused is not null)
            {
                return refused.ToCompatResult();
            }

            var client = clients.CreateClient(TypeId);
            var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => client.GetAsync(new Uri($"http://flaky.example.test/queue/{i}"))));
            foreach (var response in responses)
            {
                response.Dispose();
            }

            await RunDuringAsync();
            return Down ? throw new HttpRequestException("down") : HomePort.Web.Compat.OrganizrResponse.Success(new { queue = 0 });
        }

        public static HomepageWidgets Catalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(FlakyWidget)]);
    }

    /// <summary>Answers 200 after a short, varying wait, so answers to parallel requests arrive together.</summary>
    private sealed class SlowAnswers : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Random.Shared.Next(0, 3), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>Records and refuses every outbound request.</summary>
    private sealed class OutboundCalls : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Uri?> _requests = new();

        public IReadOnlyList<Uri?> Requests => [.. _requests];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Enqueue(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
