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

    private static readonly SemaphoreSlim BackupNaming = new(1, 1);
    private static readonly string[] TemporaryFiles = ["", "-journal", "-wal", "-shm"];

    /// <summary>Adds <see cref="HomePortDb"/> (SQLite in <paramref name="dataPath"/>), <see cref="SecretStore"/> and <see cref="SettingsStore"/>.</summary>
    /// <param name="secretFileFolder">Where a setting may read a secret from a file (<see cref="SecretFileRule"/>).</param>
    public static void AddHomePortData(this IHostApplicationBuilder builder, string dataPath, string? secretFileFolder = null)
    {
        Directory.CreateDirectory(dataPath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataPath, DatabaseFileName),
            ForeignKeys = true,
        }.ToString();

        builder.Services.AddDbContext<HomePortDb>(options => options.UseSqlite(connectionString));
        builder.Services.AddSingleton(new SecretFileRule(secretFileFolder, dataPath));
        builder.Services.AddScoped<SecretStore>();
        builder.Services.AddScoped<SettingsStore>();
        builder.Services.AddSingleton(TimeProvider.System);
    }

    /// <summary>
    /// Applies pending migrations, first copying an existing database to <c>backups/homeport-&lt;utc time&gt;.db</c>, then
    /// the startup data fixes (<see cref="ClearReservedEmailsAsync"/>, <see cref="UserIdentifier.FillAsync"/>).
    /// </summary>
    public static async Task MigrateHomePortDataAsync(this IHost app, CancellationToken cancellationToken = default)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseSetup));
        if (scope.ServiceProvider.GetRequiredService<SecretFileRule>().FolderProblem is { } folderProblem)
        {
            LogSecretFileFolder(logger, folderProblem);
        }

        await MigrateAsync(db, time, logger, cancellationToken);
        await TabSandboxMigration.ApplyAsync(db, time, cancellationToken);
        await NewInstallDefaults.ApplyAsync(db, time, cancellationToken);
        // Before anything looks for an account by name.
        try
        {
            if (await UserIdentifier.FillAsync(db, cancellationToken) is > 0 and var filled)
            {
                LogIdentifiersFilled(logger, filled);
            }
        }
        catch (Exception exception) when (exception is DbUpdateException or SqliteException)
        {
            // Not saved with whatever is saved next.
            db.ChangeTracker.Clear();
            // Without any keys, HomePort would miss that a new account's name is taken.
            if (!await db.UserIdentifiers.AnyAsync(cancellationToken))
            {
                LogNoIdentifiers(logger, exception);
                throw;
            }

            LogIdentifiersNotFilled(logger, exception);
        }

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
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(databasePath)!, BackupFolderName)).FullName;
            var temporary = CreateTemporaryBackup(folder);
            try
            {
                BackUp(databasePath, temporary);
                backup = await KeepBackupAsync(temporary, folder, time.GetUtcNow(), cancellationToken);
            }
            finally
            {
                DeleteTemporaryBackup(temporary);
            }

            LogBackedUp(logger, backup, pending.Count);
        }

        await db.Database.MigrateAsync(cancellationToken);
        LogMigrated(logger, pending[^1]);
        return backup;
    }

    /// <summary>
    /// A new, empty, owner-only file in <paramref name="folder"/> for a backup in the making, under a name no backup route
    /// lists (<c>.incomplete-&lt;id&gt;.tmp</c>), so an unfinished copy is never served. Readable by no one else, even
    /// for a moment.
    /// </summary>
    public static string CreateTemporaryBackup(string folder)
    {
        var temporary = Path.Combine(folder, $".incomplete-{Guid.NewGuid():N}.tmp");
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        new FileStream(temporary, create).Dispose();
        return temporary;
    }

    /// <summary>Deletes a temporary backup and what SQLite may have left beside it.</summary>
    public static void DeleteTemporaryBackup(string temporary)
    {
        foreach (var suffix in TemporaryFiles)
        {
            File.Delete(temporary + suffix);
        }
    }

    /// <summary>
    /// Gives a finished copy its backup name, <c>homeport-&lt;yyyyMMddHHmmss&gt;.db</c> (UTC), or with <c>-2</c> to
    /// <c>-99</c> when backups land in the same second, and never replaces one: every backup HomePort makes (before
    /// migrations, before a restore, by hand, scheduled) comes through here. The number comes after the highest one that
    /// second already has, never in a gap a deleted backup left, so the numbers keep the order the backups were made in
    /// (the retention sorts by them). Returns the full path.
    /// </summary>
    /// <remarks>
    /// <see cref="File.Move(string, string, bool)"/> without overwrite is only atomic on Windows: on Linux .NET checks
    /// that the target is free and then renames, which replaces a file another backup moved there in between. So names
    /// are picked and files moved by one backup at a time; only this process makes backups.
    /// </remarks>
    /// <param name="kept">Called with the final path before another backup can be named (to write a note beside it).</param>
    public static async Task<string> KeepBackupAsync(
        string temporary, string folder, DateTimeOffset time, CancellationToken cancellationToken, Action<string>? kept = null)
    {
        var stamp = time.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        await BackupNaming.WaitAsync(cancellationToken);
        try
        {
            var first = 1;
            foreach (var existing in Directory.EnumerateFiles(folder, $"homeport-{stamp}*.db"))
            {
                first = Math.Max(first, BackupNumber(Path.GetFileName(existing)) + 1);
            }

            for (var n = first; n <= 99; n++)
            {
                var name = n == 1 ? $"homeport-{stamp}.db" : $"homeport-{stamp}-{n.ToString(System.Globalization.CultureInfo.InvariantCulture)}.db";
                var path = Path.Combine(folder, name);
                if (File.Exists(path))
                {
                    continue;
                }

                try
                {
                    File.Move(temporary, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    continue;
                }

                kept?.Invoke(path);
                return path;
            }
        }
        finally
        {
            BackupNaming.Release();
        }

        throw new IOException("Too many backups in one second.");
    }

    /// <summary>The number in a backup's name: 1 for <c>homeport-&lt;stamp&gt;.db</c>, n for <c>homeport-&lt;stamp&gt;-n.db</c>.</summary>
    public static int BackupNumber(string name)
    {
        // "homeport-" and the 14-digit stamp, then "-n".
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.Length > 24 && stem[23] == '-' &&
            int.TryParse(stem.AsSpan(24), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : 1;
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

    [LoggerMessage(EventId = 106, Level = LogLevel.Error, Message = "{Problem}")]
    private static partial void LogSecretFileFolder(ILogger logger, string problem);

    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "Backed up the database to {Backup} before applying {Count} migration(s)")]
    private static partial void LogBackedUp(ILogger logger, string backup, int count);

    [LoggerMessage(EventId = 101, Level = LogLevel.Information, Message = "Database is up to date ({Latest})")]
    private static partial void LogMigrated(ILogger logger, string latest);

    [LoggerMessage(EventId = 104, Level = LogLevel.Warning, Message = "Couldn't update the account identifiers for sign-in, so HomePort starts with the ones it has and tries again at the next start. Check that the data folder can be written to and has space left")]
    private static partial void LogIdentifiersNotFilled(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 105, Level = LogLevel.Critical, Message = "HomePort can't start: it couldn't save the account identifiers it needs for sign-in, and there are none yet. Check that the database file and the data folder can be written to and have space left, then start HomePort again")]
    private static partial void LogNoIdentifiers(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 103, Level = LogLevel.Information, Message = "Indexed {Count} account identifier(s) for sign-in and collision checks")]
    private static partial void LogIdentifiersFilled(ILogger logger, int count);
}
