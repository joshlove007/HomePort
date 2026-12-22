using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Backups;

/// <summary>Every backup HomePort makes gets its own name, whatever made it.</summary>
public sealed class BackupNamingTests
{
    [Fact]
    public async Task The_copy_before_migrations_never_replaces_a_backup_made_in_the_same_second()
    {
        using var data = new TempDirectory();
        var path = Path.Combine(data.Path, DatabaseSetup.DatabaseFileName);
        using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            old.Open();
            using var command = old.CreateCommand();
            command.CommandText = "CREATE TABLE Marker (Value TEXT); INSERT INTO Marker VALUES ('from before');";
            command.ExecuteNonQuery();
        }

        // The safety copy a restore took a moment earlier, in the same second.
        var clock = new FixedTime(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero));
        var folder = Directory.CreateDirectory(Path.Combine(data.Path, DatabaseSetup.BackupFolderName)).FullName;
        var safety = Path.Combine(folder, "homeport-20310203040506.db");
        await File.WriteAllTextAsync(safety, "the safety copy", TestContext.Current.CancellationToken);

        string? backup;
        await using (var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>()
            .UseSqlite($"Data Source={path};Pooling=False")
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options))
        {
            backup = await DatabaseSetup.MigrateAsync(db, clock, NullLogger.Instance, TestContext.Current.CancellationToken);
        }

        Assert.Equal(Path.Combine(folder, "homeport-20310203040506-2.db"), backup);
        Assert.Equal("the safety copy", await File.ReadAllTextAsync(safety, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(folder, ".incomplete-*"));
    }

    [Fact]
    public async Task Backups_are_ordered_by_their_names_time_and_number_not_by_file_times()
    {
        using var data = new TempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(data.Path, DatabaseSetup.BackupFolderName)).FullName;
        string[] newestFirst =
        [
            "homeport-20310203040507.db",
            "homeport-20310203040506-10.db",
            "homeport-20310203040506-9.db",
            "homeport-20310203040506-2.db",
            "homeport-20310203040506.db",
        ];

        // A coarse file system (or a copied data folder) gives them all the same time; the oldest name is written last.
        var sameTime = new DateTime(2031, 2, 3, 4, 5, 8, DateTimeKind.Utc);
        foreach (var name in newestFirst)
        {
            var path = Path.Combine(folder, name);
            await File.WriteAllTextAsync(path, name, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(path, sameTime);
        }

        Assert.Equal(newestFirst, HomePort.Web.Compat.DatabaseBackups.List(folder).Select(b => b.Name));
    }

    [Fact]
    public async Task A_new_backup_is_numbered_after_the_highest_of_its_second_not_into_a_gap()
    {
        using var data = new TempDirectory();
        var clock = new FixedTime(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero));
        var folder = Directory.CreateDirectory(Path.Combine(data.Path, DatabaseSetup.BackupFolderName)).FullName;

        // The first backup of that second was pruned; the second one is still there.
        await File.WriteAllTextAsync(Path.Combine(folder, "homeport-20310203040506-2.db"), "older", TestContext.Current.CancellationToken);
        var temporary = DatabaseSetup.CreateTemporaryBackup(folder);

        var kept = await DatabaseSetup.KeepBackupAsync(temporary, folder, clock.GetUtcNow(), TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(folder, "homeport-20310203040506-3.db"), kept);
        Assert.False(File.Exists(Path.Combine(folder, "homeport-20310203040506.db")));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
