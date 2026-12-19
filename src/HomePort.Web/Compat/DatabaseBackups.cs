using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Backups;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>One backup file as the backup routes list it: its name, size and time (UTC), never its path.</summary>
internal sealed record BackupFile(string Name, long Size, DateTime Created);

/// <summary>
/// Copies of HomePort's own database in <c>&lt;DataPath&gt;/backups</c>, made with the same online backup as the copy
/// <see cref="DatabaseSetup"/> takes before migrations (<c>homeport-&lt;yyyyMMddHHmmss&gt;.db</c>). A backup holds what
/// the database holds: password hashes, user data and the stored secrets, which stay encrypted with the Data
/// Protection keys in <c>&lt;DataPath&gt;/keys</c> (not part of the backup). Only names matching
/// <see cref="IsBackupName"/> are ever listed, opened or deleted, so nothing else in the folder is reachable.
/// </summary>
internal static partial class DatabaseBackups
{
    private static readonly SemaphoreSlim Naming = new(1, 1);
    private static readonly string[] SqliteFiles = ["", "-journal", "-wal", "-shm"];
    public static string DatabasePath(HomePortDb db) =>
        Path.GetFullPath(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource);

    public static string Folder(HomePortDb db) =>
        Path.Combine(Path.GetDirectoryName(DatabasePath(db))!, DatabaseSetup.BackupFolderName);

    /// <summary><c>homeport-20261219064000.db</c>, or with <c>-2</c> to <c>-99</c> for more than one in a second.</summary>
    public static bool IsBackupName(string? name) => name is not null && BackupName().IsMatch(name);

    /// <summary>Newest first.</summary>
    public static List<BackupFile> List(HomePortDb db)
    {
        var folder = new DirectoryInfo(Folder(db));
        if (!folder.Exists)
        {
            return [];
        }

        return
        [
            .. folder.EnumerateFiles("homeport-*.db")
                .Where(file => IsBackupName(file.Name))
                .Select(file => new BackupFile(file.Name, file.Length, file.LastWriteTimeUtc))
                .OrderByDescending(file => file.Created)
                .ThenByDescending(file => file.Name, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// Backs the database up now; owner-only on Linux. The copy is written under a temporary name the backup routes never
    /// match, then moved to its final name without overwriting anything (the next free one when backups start in the
    /// same second), so a backup that is unfinished or failed is never listed or served. Returns the new file.
    /// </summary>
    /// <remarks>
    /// <see cref="File.Move(string, string, bool)"/> without overwrite is only atomic on Windows: on Linux .NET checks
    /// that the target is free and then renames, which replaces a file another backup moved there in between. Two
    /// backups finishing together would both report the same name and one copy would be gone. So the name is picked and
    /// the file moved by one backup at a time (<see cref="Naming"/>); only this process makes backups through here, and
    /// the pre-migration copy is taken before it serves anything.
    /// </remarks>
    public static Task<BackupFile> CreateAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken) =>
        CreateAsync(DatabasePath(db), time, BackupNote.Manual, cancellationToken);

    /// <summary>Backs up the database at <paramref name="source"/> into the backups folder beside it; <paramref name="kind"/> is noted.</summary>
    public static async Task<BackupFile> CreateAsync(string source, TimeProvider time, string kind, CancellationToken cancellationToken)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, DatabaseSetup.BackupFolderName)).FullName;
        var stamp = time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var temporary = Path.Combine(folder, $".incomplete-{Guid.NewGuid():N}.tmp");
        try
        {
            // Created empty and owner-only first, so the copy is never readable by others, even for a moment.
            var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await new FileStream(temporary, create).DisposeAsync();
            await BackUpAsync(source, temporary, time, cancellationToken);
            var note = new BackupNote(kind, Settings.HomePortVersion.Text, DatabaseFacts.LatestMigration(temporary));
            await Naming.WaitAsync(cancellationToken);
            try
            {
                for (var n = 1; n <= 99; n++)
                {
                    var name = n == 1 ? $"homeport-{stamp}.db" : $"homeport-{stamp}-{n.ToString(CultureInfo.InvariantCulture)}.db";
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

                    note.Write(path);
                    var file = new FileInfo(path);
                    return new BackupFile(file.Name, file.Length, file.LastWriteTimeUtc);
                }
            }
            finally
            {
                Naming.Release();
            }

            throw new IOException("Too many backups in one second.");
        }
        finally
        {
            foreach (var suffix in SqliteFiles)
            {
                File.Delete(temporary + suffix);
            }
        }
    }

    // An online backup gives up at once while another connection holds a lock (a write in DELETE journal mode, WAL
    // recovery). Backups from the admin page and the schedule run beside live traffic, so they try a few more times.
    internal static async Task BackUpAsync(string source, string target, TimeProvider time, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Task.Run(() => DatabaseSetup.BackUp(source, target), cancellationToken);
                return;
            }
            catch (SqliteException exception) when (DatabaseJournal.IsBusy(exception) && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), time, cancellationToken);
            }
        }
    }

    /// <summary>The backup's full path when <paramref name="name"/> is a backup that exists, else null.</summary>
    public static string? Find(HomePortDb db, string? name)
    {
        if (!IsBackupName(name))
        {
            return null;
        }

        var folder = Path.GetFullPath(Folder(db));
        var path = Path.GetFullPath(Path.Combine(folder, name!));
        return path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path) ? path : null;
    }

    /// <summary>Deletes a backup and its note. False when <paramref name="name"/> isn't a backup that exists.</summary>
    public static bool Delete(HomePortDb db, string? name)
    {
        if (Find(db, name) is not { } path)
        {
            return false;
        }

        File.Delete(path);
        File.Delete(BackupNote.PathFor(path));
        return true;
    }

    [GeneratedRegex(@"^homeport-[0-9]{14}(-[0-9]{1,2})?\.db\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackupName();
}
