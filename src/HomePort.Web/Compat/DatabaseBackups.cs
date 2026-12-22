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
    public static string DatabasePath(HomePortDb db) =>
        Path.GetFullPath(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource);

    public static string Folder(HomePortDb db) =>
        Path.Combine(Path.GetDirectoryName(DatabasePath(db))!, DatabaseSetup.BackupFolderName);

    /// <summary><c>homeport-20261219064000.db</c>, or with <c>-2</c> to <c>-99</c> for more than one in a second.</summary>
    public static bool IsBackupName(string? name) => name is not null && BackupName().IsMatch(name);

    /// <summary>
    /// Newest first, by the time in the name (from the registered clock) and then its number (<c>-2</c>, <c>-10</c>,
    /// counted up within a second by <see cref="DatabaseSetup.KeepBackupAsync"/>), so the order doesn't depend on file
    /// times, which can be coarse or reset by copying the data folder. The retention deletes from the end of this list.
    /// </summary>
    public static List<BackupFile> List(HomePortDb db) => List(Folder(db));

    internal static List<BackupFile> List(string folder)
    {
        var directory = new DirectoryInfo(folder);
        if (!directory.Exists)
        {
            return [];
        }

        return
        [
            .. directory.EnumerateFiles("homeport-*.db")
                .Where(file => IsBackupName(file.Name))
                .Select(file => new BackupFile(file.Name, file.Length, file.LastWriteTimeUtc))
                .OrderByDescending(file => BackupCatalog.Stamp(file.Name) ?? file.Created)
                .ThenByDescending(file => DatabaseSetup.BackupNumber(file.Name))
                .ThenByDescending(file => file.Created),
        ];
    }

    /// <summary>
    /// Backs the database up now; owner-only on Linux. The copy is written under a temporary name the backup routes never
    /// match, then given its name by <see cref="DatabaseSetup.KeepBackupAsync"/>, which never overwrites a backup (the
    /// next free name when backups land in the same second, the pre-migration copy included), so a backup that is
    /// unfinished or failed is never listed or served. Returns the new file.
    /// </summary>
    public static Task<BackupFile> CreateAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken) =>
        CreateAsync(DatabasePath(db), time, BackupNote.Manual, cancellationToken);

    /// <summary>Backs up the database at <paramref name="source"/> into the backups folder beside it; <paramref name="kind"/> is noted.</summary>
    public static async Task<BackupFile> CreateAsync(string source, TimeProvider time, string kind, CancellationToken cancellationToken)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, DatabaseSetup.BackupFolderName)).FullName;
        var temporary = DatabaseSetup.CreateTemporaryBackup(folder);
        try
        {
            await BackUpAsync(source, temporary, time, cancellationToken);
            var note = new BackupNote(kind, Settings.HomePortVersion.Text, DatabaseFacts.LatestMigration(temporary));

            void SaveOrDelete(string kept)
            {
                try
                {
                    note.Save(kept);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    File.Delete(kept);
                    throw;
                }
            }

            // A restore's safety copy must say what it is (the retention spares it by its note): without one it fails,
            // and the unmarked copy goes again, since the restore doesn't happen.
            var path = await DatabaseSetup.KeepBackupAsync(temporary, folder, time.GetUtcNow(), cancellationToken,
                kind == BackupNote.BeforeRestore ? SaveOrDelete : note.Write);
            var file = new FileInfo(path);
            return new BackupFile(file.Name, file.Length, file.LastWriteTimeUtc);
        }
        finally
        {
            DatabaseSetup.DeleteTemporaryBackup(temporary);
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

    /// <summary>
    /// Deletes a backup and its note. False when <paramref name="name"/> isn't a backup that exists; an I/O error deleting
    /// the backup itself is thrown. A note left behind is harmless (never listed), so it doesn't fail the delete.
    /// </summary>
    public static bool Delete(HomePortDb db, string? name)
    {
        if (Find(db, name) is not { } path)
        {
            return false;
        }

        File.Delete(path);
        try
        {
            File.Delete(BackupNote.PathFor(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return true;
    }

    [GeneratedRegex(@"^homeport-[0-9]{14}(-[0-9]{1,2})?\.db\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackupName();
}
