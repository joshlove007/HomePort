using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class DatabaseTests
{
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
        var first = await DatabaseSetup.ClearReservedEmailsAsync(db, TimeProvider.System, logger, cancel);
        var second = await DatabaseSetup.ClearReservedEmailsAsync(db, TimeProvider.System, logger, cancel);

        Assert.Equal(1, first);
        Assert.Equal(0, second);
        Assert.Null(await db.Users.Where(u => u.Id == guestLike.Id).Select(u => u.Email).SingleAsync(cancel));
        Assert.Equal(ordinary.Email, await db.Users.Where(u => u.Id == ordinary.Id).Select(u => u.Email).SingleAsync(cancel));
        var audit = await db.AuditLog.SingleAsync(a => a.Action == "user.update" && a.Detail!.Contains("had-guest-email"), cancel);
        Assert.Contains(User.GuestEmail, audit.Detail, StringComparison.Ordinal);
    }
}
