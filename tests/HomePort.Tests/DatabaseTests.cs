using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class DatabaseTests
{
    [Fact]
    public async Task Existing_custom_null_sandboxes_are_preserved_once_but_new_nulls_stay_unsandboxed()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(setting => setting.Name == TabSandboxMigration.Marker).ExecuteDeleteAsync(cancel);
            db.Tabs.AddRange(
                new Tab { Name = "old-null", IframeSecurity = IframeSecurity.Custom },
                new Tab { Name = "old-empty", IframeSecurity = IframeSecurity.Custom, IframeSandbox = "" },
                new Tab { Name = "old-recommended" });
            await db.SaveChangesAsync(cancel);
            await TabSandboxMigration.ApplyAsync(db, TimeProvider.System, cancel);
            Assert.Equal("", (await db.Tabs.AsNoTracking().SingleAsync(tab => tab.Name == "old-null", cancel)).IframeSandbox);
            Assert.Equal("", (await db.Tabs.AsNoTracking().SingleAsync(tab => tab.Name == "old-empty", cancel)).IframeSandbox);
            Assert.Null((await db.Tabs.AsNoTracking().SingleAsync(tab => tab.Name == "old-recommended", cancel)).IframeSandbox);
            db.Tabs.Add(new Tab { Name = "new-null", IframeSecurity = IframeSecurity.Custom });
            await db.SaveChangesAsync(cancel);
            await TabSandboxMigration.ApplyAsync(db, TimeProvider.System, cancel);
            Assert.Null((await db.Tabs.AsNoTracking().SingleAsync(tab => tab.Name == "new-null", cancel)).IframeSandbox);
        });
    }

    [Fact]
    public async Task What_following_SHIP_did_to_an_account_goes_with_it_and_one_person_has_one_account()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var factory = new HomePortFactory();
        var one = await factory.AddUserAsync("ship-one", GroupLevels.User);
        var two = await factory.AddUserAsync("ship-two", GroupLevels.User);
        var person = Guid.NewGuid();
        await factory.UpdateAsync(async db =>
        {
            // Members can be named before their group or person is known. An unknown reason is only text.
            db.ShipGroupMembers.Add(new ShipGroupMember { GroupId = Guid.NewGuid(), MemberId = person });
            db.ShipAccounts.Add(new ShipAccount { UserId = one.Id, ShipId = person, BlockedReason = "from-the-future" });
            db.ShipAccounts.Add(new ShipAccount { UserId = two.Id });
            await db.SaveChangesAsync(cancel);
        });
        await factory.UpdateAsync(db => Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            (await db.ShipAccounts.SingleAsync(a => a.UserId == two.Id, cancel)).ShipId = person;
            await db.SaveChangesAsync(cancel);
        }));

        await factory.UpdateAsync(async db =>
        {
            await HomePort.Web.Users.UserRules.DeleteAsync(db, await db.Users.SingleAsync(u => u.Id == one.Id, cancel), cancel);
            Assert.Equal(two.Id, (await db.ShipAccounts.AsNoTracking().SingleAsync(cancel)).UserId);
        });
    }

    [Fact]
    public async Task Tabs_that_existed_before_iframe_presets_become_recommended()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-presets-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using (var db = new HomePortDb(options))
            {
                var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
                var all = db.Database.GetMigrations().ToList();
                var presets = all.FindIndex(m => m.EndsWith("_AddIframeSecurity", StringComparison.Ordinal));
                Assert.True(presets > 0, "The iframe presets migration is missing");
                await migrator.MigrateAsync(all[presets - 1], cancel);

                // A tab as an older version stored it: fill every required column the old schema has.
                var connection = db.Database.GetDbConnection();
                await connection.OpenAsync(cancel);
                var columns = new List<string>();
                await using (var info = connection.CreateCommand())
                {
                    info.CommandText = "SELECT name FROM pragma_table_info('Tabs') WHERE \"notnull\" = 1 AND dflt_value IS NULL AND pk = 0";
                    await using var reader = await info.ExecuteReaderAsync(cancel);
                    while (await reader.ReadAsync(cancel))
                    {
                        columns.Add(reader.GetString(0));
                    }
                }

                await using (var insert = connection.CreateCommand())
                {
                    insert.CommandText = $"INSERT INTO Tabs ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", columns.Select(_ => "0"))})";
                    await insert.ExecuteNonQueryAsync(cancel);
                }

                await connection.CloseAsync();
                await migrator.MigrateAsync(cancellationToken: cancel);
            }

            await using (var db = new HomePortDb(options))
            {
                Assert.Equal(IframeSecurity.Recommended, await db.Tabs.Select(t => t.IframeSecurity).SingleAsync(cancel));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task First_start_creates_the_database_with_the_default_groups_and_no_backup()
    {
        using var factory = new HomePortFactory { FirstRun = true };

        await factory.UpdateAsync(async db =>
        {
            var groups = await db.Groups.OrderBy(g => g.Id).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal([0, 1, 2, 3, 4, 999], groups.Select(g => g.Id));
            Assert.Equal(["Admin", "Co-Admin", "Super User", "Power User", "User", "Guest"], groups.Select(g => g.Name));
            Assert.Equal(4, Assert.Single(groups, g => g.IsDefault).Id);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        });

        Assert.True(File.Exists(factory.DatabasePath));
        Assert.False(Directory.Exists(Path.Combine(factory.DataPath, DatabaseSetup.BackupFolderName)));
    }

    [Fact]
    public async Task An_existing_database_is_backed_up_before_pending_migrations_run()
    {
        using var factory = new HomePortFactory();
        // A database from "an older version": it has data but not the latest migrations.
        using (var old = new SqliteConnection($"Data Source={factory.DatabasePath};Pooling=False"))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = "CREATE TABLE Marker (Value TEXT); INSERT INTO Marker VALUES ('from before');";
            command.ExecuteNonQuery();
        }

        _ = factory.Services;

        var backup = Assert.Single(Directory.GetFiles(Path.Combine(factory.DataPath, DatabaseSetup.BackupFolderName)));
        Assert.Matches(@"homeport-\d{14}\.db$", backup);
        using (var copy = new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False"))
        {
            copy.Open();
            using var command = copy.CreateCommand();
            command.CommandText = "SELECT Value FROM Marker";
            Assert.Equal("from before", command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'Users'";
            Assert.Equal(0L, command.ExecuteScalar());
        }

        await factory.UpdateAsync(async db => Assert.Equal(6, await db.Groups.CountAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task No_backup_when_nothing_is_pending()
    {
        using var factory = new HomePortFactory();
        _ = factory.Services;

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var backup = await DatabaseSetup.MigrateAsync(db, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.Null(backup);
    }

    [Fact]
    public async Task Startup_clears_the_reserved_guest_email_from_existing_accounts_and_audits_it()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var factory = new HomePortFactory();
        var guestLike = await factory.AddUserAsync("had-guest-email", GroupLevels.User);
        var ordinary = await factory.AddUserAsync("keeps-email", GroupLevels.User);
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == guestLike.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, " Guest@GUEST.com"), cancel));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var first = await IdentityStartup.ClearReservedEmailsAsync(db, new IdentityAudit(), TimeProvider.System, logger, cancel);
        var second = await IdentityStartup.ClearReservedEmailsAsync(db, new IdentityAudit(), TimeProvider.System, logger, cancel);

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.Null(await db.Users.Where(u => u.Id == guestLike.Id).Select(u => u.Email).SingleAsync(cancel));
        Assert.Equal(ordinary.Email, await db.Users.Where(u => u.Id == ordinary.Id).Select(u => u.Email).SingleAsync(cancel));
        var audit = await db.AuditLog.SingleAsync(a => a.Action == "user.update" && a.Detail!.Contains("had-guest-email"), cancel);
        Assert.Contains(User.GuestEmail, audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plans_rigging_tokens_made_before_sharing_become_shared_once_per_client_ref()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-shared-plans-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using (var db = new HomePortDb(options))
            {
                var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
                var all = db.Database.GetMigrations().ToList();
                var sharing = all.FindIndex(m => m.EndsWith("_ShareRiggingPlans", StringComparison.Ordinal));
                Assert.True(sharing > 0, "The shared plans migration is missing");
                await migrator.MigrateAsync(all[sharing - 1], cancel);

                var connection = db.Database.GetDbConnection();
                await connection.OpenAsync(cancel);
                await ExecuteAsync(connection, "PRAGMA foreign_keys = OFF", cancel);
                foreach (var (id, kind, owner) in new[] { (1, "service", "rigging"), (2, "service", "rigging"), (3, "agent", "rigging"), (4, "service", "external") })
                {
                    await InsertAsync(connection, "ApiTokens", new() { ["Id"] = id, ["Kind"] = kind, ["OwnerScope"] = owner, ["Name"] = $"t{id}", ["TokenHash"] = $"h{id}" }, cancel);
                }

                foreach (var (id, token, clientRef) in new (string, int, string?)[] { ("a", 1, "x"), ("b", 2, "x"), ("c", 3, "x"), ("d", 4, "y"), ("e", 1, null) })
                {
                    await InsertAsync(connection, "AgentPlans", new() { ["Id"] = id, ["CreatedByTokenId"] = token, ["ClientRef"] = clientRef }, cancel);
                }

                await connection.CloseAsync();
                await migrator.MigrateAsync(cancellationToken: cancel);
            }

            await using (var db = new HomePortDb(options))
            {
                var shared = await db.AgentPlans.OrderBy(p => p.Id).Select(p => p.SharedOwner).ToListAsync(cancel);
                Assert.Equal(["rigging", null, null, null, "rigging"], shared);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Gated_apps_from_before_the_start_page_setting_stay_off_it()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-start-page-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using (var db = new HomePortDb(options))
            {
                var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
                var all = db.Database.GetMigrations().ToList();
                var setting = all.FindIndex(m => m.EndsWith("_AddGatedAppShowOnStartPage", StringComparison.Ordinal));
                Assert.True(setting > 0, "The start page migration is missing");
                await migrator.MigrateAsync(all[setting - 1], cancel);

                var connection = db.Database.GetDbConnection();
                await connection.OpenAsync(cancel);
                await InsertAsync(connection, "GatedApps", new() { ["Id"] = 1, ["Host"] = "wiki.example.com", ["BackendUrl"] = "http://192.168.0.24/", ["PathRules"] = "[]", ["HeaderRules"] = "[]",
                    ["AllowedUserIds"] = "[]", ["AllowedGroupIds"] = "[]", ["LanCidrs"] = "[]", ["PathPrefixes"] = "[]", ["CookieAllowList"] = "[]", ["ExtraFrameAncestors"] = "[]" }, cancel);
                await connection.CloseAsync();
                await migrator.MigrateAsync(cancellationToken: cancel);
            }

            await using (var db = new HomePortDb(options))
            {
                var app = await db.GatedApps.SingleAsync(cancel);
                Assert.Equal(("wiki.example.com", false), (app.Host, app.ShowOnStartPage));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Gated_apps_that_existed_before_header_rules_keep_working_with_none()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-header-rules-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using (var db = new HomePortDb(options))
            {
                var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
                var all = db.Database.GetMigrations().ToList();
                var headers = all.FindIndex(m => m.EndsWith("_AddGateHeaderRules", StringComparison.Ordinal));
                Assert.True(headers > 0, "The header rules migration is missing");
                await migrator.MigrateAsync(all[headers - 1], cancel);

                var connection = db.Database.GetDbConnection();
                await connection.OpenAsync(cancel);
                await InsertAsync(connection, "GatedApps", new() { ["Id"] = 1, ["Host"] = "wiki.example.com", ["BackendUrl"] = "http://192.168.0.24/", ["PathRules"] = """[{"Prefix":"/admin","Access":"Public"}]""",
                    ["AllowedUserIds"] = "[]", ["AllowedGroupIds"] = "[]", ["LanCidrs"] = "[]", ["PathPrefixes"] = "[]", ["CookieAllowList"] = "[]", ["ExtraFrameAncestors"] = "[]" }, cancel);
                await connection.CloseAsync();
                await migrator.MigrateAsync(cancellationToken: cancel);
            }

            await using (var db = new HomePortDb(options))
            {
                var app = await db.GatedApps.SingleAsync(cancel);
                Assert.Empty(app.HeaderRules);
                Assert.Equal(("wiki.example.com", "/admin"), (app.Host, Assert.Single(app.PathRules).Prefix));

                app.HeaderRules.Add(new GateHeaderRule { Direction = GateHeaderDirection.Response, Action = GateHeaderAction.Remove, Name = "Server" });
                await db.SaveChangesAsync(cancel);
            }

            await using (var db = new HomePortDb(options))
            {
                Assert.Equal("Server", Assert.Single((await db.GatedApps.SingleAsync(cancel)).HeaderRules).Name);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Going_back_before_app_addresses_removes_path_mode_apps_and_gives_their_tabs_the_apps_address()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-path-down-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using var db = new HomePortDb(options);
            var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            var all = db.Database.GetMigrations().ToList();
            var addresses = all.FindIndex(m => m.EndsWith("_AddGatedAppBarAndAddresses", StringComparison.Ordinal));
            Assert.True(addresses > 0, "The app addresses migration is missing");
            await migrator.MigrateAsync(all[addresses], cancel);

            var connection = db.Database.GetDbConnection();
            await connection.OpenAsync(cancel);
            await InsertAsync(connection, "Tabs", new() { ["Id"] = 1, ["Name"] = "Jellyfin", ["Url"] = "https://portal.example.com/jelly/" }, cancel);
            await InsertAsync(connection, "Tabs", new() { ["Id"] = 2, ["Name"] = "Sonarr", ["Url"] = "https://elsewhere.example.com/" }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 1, ["Host"] = "portal.example.com", ["PathPrefix"] = "/jelly", ["BackendUrl"] = "http://192.168.0.22:8096/", ["TabId"] = 1 }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 2, ["Host"] = "portal.example.com", ["PathPrefix"] = "/sonarr", ["BackendUrl"] = "http://192.168.0.23:8989/", ["TabId"] = 2 }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 3, ["Host"] = "wiki.example.com", ["BackendUrl"] = "http://192.168.0.24/" }, cancel);
            // HomePort on a port of its own: the tab's address has it, the app's host doesn't.
            await InsertAsync(connection, "Tabs", new() { ["Id"] = 3, ["Name"] = "Radarr", ["Url"] = "https://Portal.example.com:8443/radarr/" }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 4, ["Host"] = "portal.example.com", ["PathPrefix"] = "/radarr", ["BackendUrl"] = "http://192.168.0.25:7878/", ["TabId"] = 3 }, cancel);
            // The prefix only counts at the start of the path, as a whole segment: not in a longer name or a query.
            await InsertAsync(connection, "Tabs", new() { ["Id"] = 4, ["Name"] = "Music", ["Url"] = "https://portal.example.com/music-old/?next=/music" }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 5, ["Host"] = "portal.example.com", ["PathPrefix"] = "/music", ["BackendUrl"] = "http://192.168.0.26/", ["TabId"] = 4 }, cancel);
            await InsertAsync(connection, "Tabs", new() { ["Id"] = 5, ["Name"] = "Books", ["Url"] = "https://portal.example.com:8443?next=/books" }, cancel);
            await InsertAsync(connection, "GatedApps", new() { ["Id"] = 6, ["Host"] = "portal.example.com", ["PathPrefix"] = "/books", ["BackendUrl"] = "http://192.168.0.27/", ["TabId"] = 5 }, cancel);
            await InsertAsync(connection, "GateHandshakeCodes", new() { ["Id"] = "code", ["AppId"] = 1, ["SessionId"] = "s" }, cancel);

            await migrator.MigrateAsync(all[addresses - 1], cancel);

            Assert.Equal(["wiki.example.com"], await ReadAsync(connection, """SELECT "Host" FROM "GatedApps" """, cancel));
            Assert.Empty(await ReadAsync(connection, """SELECT "Id" FROM "GateHandshakeCodes" """, cancel));
            // The tab that opened the path-mode app opens the app itself again; one pointing elsewhere is left alone.
            Assert.Equal(["http://192.168.0.22:8096/", "https://elsewhere.example.com/", "http://192.168.0.25:7878/", "https://portal.example.com/music-old/?next=/music",
                    "https://portal.example.com:8443?next=/books"],
                await ReadAsync(connection, """SELECT "Url" FROM "Tabs" ORDER BY "Id" """, cancel));
            await connection.CloseAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task<List<string>> ReadAsync(System.Data.Common.DbConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancel);
        var values = new List<string>();
        while (await reader.ReadAsync(cancel))
        {
            values.Add(reader.GetValue(0).ToString()!);
        }

        return values;
    }

    [Fact]
    public async Task Account_identifiers_are_indexed_as_they_change_and_filled_for_accounts_from_before()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"homeport-identifiers-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options;
            await using var db = new HomePortDb(options);
            await db.Database.MigrateAsync(cancel);

            var user = new User { Username = "Élodie", Email = "ELODIE@Example.test", OtherEmails = "home@example.test\nwork@example.test" };
            db.Users.Add(user);
            await db.SaveChangesAsync(cancel);
            Assert.Equal(
                ["email:elodie@example.test", "other:home@example.test", "other:work@example.test", "username:élodie"],
                await KeysAsync(db, user.Id));

            user.Email = null;
            user.PrincipalName = "elodie@corp.example.test";
            user.OtherEmails = "home@example.test";
            await db.SaveChangesAsync(cancel);
            Assert.Equal(["other:home@example.test", "principal:elodie@corp.example.test", "username:élodie"], await KeysAsync(db, user.Id));

            db.Users.Remove(user);
            await db.SaveChangesAsync(cancel);
            Assert.False(await db.UserIdentifiers.AnyAsync(cancel));

            // Two pages hold the same account and each changes a different identifier: neither undoes the other's.
            var shared = new User { Username = "Carol", Email = "carol@example.test" };
            db.Users.Add(shared);
            await db.SaveChangesAsync(cancel);
            await using (var first = new HomePortDb(options))
            await using (var second = new HomePortDb(options))
            {
                var inFirst = await first.Users.SingleAsync(u => u.Id == shared.Id, cancel);
                var inSecond = await second.Users.SingleAsync(u => u.Id == shared.Id, cancel);
                inFirst.Email = "carol@new.example.test";
                await first.SaveChangesAsync(cancel);
                inSecond.PrincipalName = "carol@corp.example.test";
                await second.SaveChangesAsync(cancel);
            }

            Assert.Equal(["email:carol@new.example.test", "principal:carol@corp.example.test", "username:carol"], await KeysAsync(db, shared.Id));

            // A save that fails (a user name taken) leaves nothing behind for the retry with another name.
            db.Users.Add(new User { Username = "Dave" });
            await db.SaveChangesAsync(cancel);
            var renamed = await db.Users.SingleAsync(u => u.Id == shared.Id, cancel);
            renamed.Username = "dave";
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(cancel));
            renamed.Username = "Caroline";
            await db.SaveChangesAsync(cancel);
            Assert.Equal(["email:carol@new.example.test", "principal:carol@corp.example.test", "username:caroline"], await KeysAsync(db, shared.Id));
            db.Users.RemoveRange(await db.Users.ToListAsync(cancel));
            await db.SaveChangesAsync(cancel);

            // Accounts saved before the table existed (here: written around the model) get theirs at startup, once.
            await db.Database.OpenConnectionAsync(cancel);
            await InsertAsync(db.Database.GetDbConnection(), "Users", new() { ["Id"] = 7, ["Username"] = "Bob", ["Email"] = " BOB@example.test " }, cancel);
            Assert.Equal(2, await UserIdentifier.FillAsync(db, cancel));
            Assert.Equal(0, await UserIdentifier.FillAsync(db, cancel));
            Assert.Equal(["email:bob@example.test", "username:bob"], await KeysAsync(db, 7));

            // Keys an earlier version made are brought in line at startup, with the one it looks for kept; the accounts
            // don't change, also when two now have the same key.
            await InsertAsync(db.Database.GetDbConnection(), "Users", new() { ["Id"] = 8, ["Username"] = "Zoe\u0308" }, cancel);
            await InsertAsync(db.Database.GetDbConnection(), "Users", new() { ["Id"] = 9, ["Username"] = "Zo\u00eb" }, cancel);
            db.ChangeTracker.Clear();
            db.UserIdentifiers.AddRange(
                new UserIdentifier { UserId = 8, Kind = "username", Key = "zoe\u0308" },
                new UserIdentifier { UserId = 9, Kind = "username", Key = "zo\u00eb" },
                new UserIdentifier { UserId = 9, Kind = "email", Key = "gone@example.test" });
            await db.SaveChangesAsync(cancel);
            db.ChangeTracker.Clear();
            Assert.Equal(1, await UserIdentifier.FillAsync(db, cancel));
            Assert.Equal(0, await UserIdentifier.FillAsync(db, cancel));
            Assert.Equal(["username:zoe\u0308", "username:zo\u00eb"], await KeysAsync(db, 8));
            Assert.Equal(["username:zo\u00eb"], await KeysAsync(db, 9));
            Assert.Equal(["Zoe\u0308", "Zo\u00eb"], await db.Users.Where(u => u.Id > 7).OrderBy(u => u.Id).Select(u => u.Username).ToListAsync(cancel));

            // A save keeps both keys too.
            var chloe = new User { Username = "Chloe\u0308" };
            db.Users.Add(chloe);
            await db.SaveChangesAsync(cancel);
            Assert.Equal(["username:chloe\u0308", "username:chlo\u00eb"], await KeysAsync(db, chloe.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }

        static async Task<List<string>> KeysAsync(HomePortDb db, int userId) =>
            [.. (await db.UserIdentifiers.AsNoTracking().Where(row => row.UserId == userId).ToListAsync()).Select(row => $"{row.Kind}:{row.Key}").Order(StringComparer.Ordinal)];
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    // Without any keys a taken name would go unnoticed later.
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task HomePort_only_starts_with_account_identifiers_it_cant_update_when_it_has_some(bool readOnly, bool hasKeys)
    {
        var cancel = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, DatabaseSetup.DatabaseFileName);
        await using (var db = Open())
        {
            await db.Database.MigrateAsync(cancel);
            db.Users.Add(new User { Username = "Zo\u00eb", Email = "zoe@example.test" });
            await db.SaveChangesAsync(cancel);
            await TabSandboxMigration.ApplyAsync(db, TimeProvider.System, cancel);
            await db.UserIdentifiers.Where(row => !hasKeys || row.Kind == UserIdentifier.EmailKind).ExecuteDeleteAsync(cancel);
            if (!readOnly)
            {
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_keys BEFORE INSERT ON UserIdentifiers BEGIN SELECT RAISE(ABORT, 'full'); END", cancel);
            }

            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = DELETE", cancel);
        }

        SqliteConnection.ClearAllPools();
        using var logs = new ListLoggerProvider();
        try
        {
            File.SetAttributes(file, readOnly ? FileAttributes.ReadOnly : FileAttributes.Normal);
            var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
            builder.Logging.AddProvider(logs);
            builder.AddHomePortData(temp.Path);
            using var app = builder.Build();
            if (!hasKeys)
            {
                await Assert.ThrowsAsync<DbUpdateException>(() => app.MigrateHomePortDataAsync(cancel));
                Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Critical && entry.Message.Contains("Check that the database file and the data folder can be written to", StringComparison.Ordinal));
                return;
            }

            await app.MigrateHomePortDataAsync(cancel);
            Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Couldn't update the account identifiers", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.SetAttributes(file, FileAttributes.Normal);
        }

        await using var after = Open();
        Assert.Equal(1, await after.UserIdentifiers.CountAsync(cancel));
        Assert.Equal("Zo\u00eb", (await AccountLookup.FindForSignInAsync(after, "Zo\u00eb", cancel))?.Username);

        HomePortDb Open() => new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private static async Task ExecuteAsync(System.Data.Common.DbConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancel);
    }

    /// <summary>Inserts a row as an older schema had it: the given values, and 0 in every other required column.</summary>
    private static async Task InsertAsync(System.Data.Common.DbConnection connection, string table, Dictionary<string, object?> values, CancellationToken cancel)
    {
        var columns = new List<string>(values.Keys);
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"SELECT name FROM pragma_table_info('{table}') WHERE \"notnull\" = 1 AND dflt_value IS NULL AND pk = 0";
            await using var reader = await info.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel))
            {
                if (!values.ContainsKey(reader.GetString(0)))
                {
                    columns.Add(reader.GetString(0));
                }
            }
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"@p{i}"))})";
        for (var i = 0; i < columns.Count; i++)
        {
            var parameter = insert.CreateParameter();
            parameter.ParameterName = $"@p{i}";
            parameter.Value = values.TryGetValue(columns[i], out var value) ? value ?? DBNull.Value : 0;
            insert.Parameters.Add(parameter);
        }

        await insert.ExecuteNonQueryAsync(cancel);
    }
}
