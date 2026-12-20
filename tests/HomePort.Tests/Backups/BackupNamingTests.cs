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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
