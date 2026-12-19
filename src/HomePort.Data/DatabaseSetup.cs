using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HomePort.Data;

/// <summary>Registers the database and brings its schema up to date at startup.</summary>
public static partial class DatabaseSetup
{
    public const string DatabaseFileName = "homeport.db";
    public const string BackupFolderName = "backups";

    /// <summary>Adds <see cref="HomePortDb"/> (SQLite in <paramref name="dataPath"/>), <see cref="SecretStore"/> and <see cref="SettingsStore"/>.</summary>
    public static void AddHomePortData(this IHostApplicationBuilder builder, string dataPath)
    {
        Directory.CreateDirectory(dataPath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataPath, DatabaseFileName),
            ForeignKeys = true,
        }.ToString();

        builder.Services.AddDbContext<HomePortDb>(options => options.UseSqlite(connectionString));
        builder.Services.AddScoped<SecretStore>();
        builder.Services.AddScoped<SettingsStore>();
        builder.Services.AddSingleton(TimeProvider.System);
    }

    /// <summary>
    /// Applies pending migrations, first copying an existing database to <c>backups/homeport-&lt;utc time&gt;.db</c>, then
    /// the startup data fixes (<see cref="ClearReservedEmailsAsync"/>).
    /// </summary>
    public static async Task MigrateHomePortDataAsync(this IHost app, CancellationToken cancellationToken = default)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseSetup));
        await MigrateAsync(db, time, logger, cancellationToken);
        await ClearReservedEmailsAsync(db, time, logger, cancellationToken);
    }

    /// <returns>The backup file, or null when there was nothing to back up.</returns>
    internal static async Task<string?> MigrateAsync(HomePortDb db, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        // Checked first: asking SQLite for the applied migrations creates an empty file.
        var databasePath = Path.GetFullPath(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource);
        var existed = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;

        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count == 0)
        {
            return null;
        }

        string? backup = null;
        if (existed)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(databasePath)!, BackupFolderName));
            backup = Path.Combine(folder.FullName, $"homeport-{time.GetUtcNow():yyyyMMddHHmmss}.db");
            BackUp(databasePath, backup);
            LogBackedUp(logger, backup, pending.Count);
        }

        await db.Database.MigrateAsync(cancellationToken);
        LogMigrated(logger, pending[^1]);
        return backup;
    }

    /// <summary>
    /// Copies the database at <paramref name="databasePath"/> to <paramref name="backupPath"/> with SQLite's online
    /// backup rather than a file copy, so changes still in the write-ahead log are included.
    /// </summary>
    public static void BackUp(string databasePath, string backupPath)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString());
        source.Open();
        target.Open();
        source.BackupDatabase(target);
    }

    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "Backed up the database to {Backup} before applying {Count} migration(s)")]
    private static partial void LogBackedUp(ILogger logger, string backup, int count);

    [LoggerMessage(EventId = 101, Level = LogLevel.Information, Message = "Database is up to date ({Latest})")]
    private static partial void LogMigrated(ILogger logger, string latest);
}
