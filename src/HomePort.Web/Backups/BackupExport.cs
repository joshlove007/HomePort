using System.Globalization;
using HomePort.Web.Compat;
using HomePort.Web.Settings;

namespace HomePort.Web.Backups;

/// <summary>Makes encrypted export archives (docs/backup.md, "Encrypted export").</summary>
internal static class BackupExport
{
    public const int MinPassphraseLength = 12;
    public const string Extension = ".hpbackup";

    /// <summary>
    /// Writes an archive of the database at <paramref name="databasePath"/> and the files in <paramref name="dataPath"/>
    /// to a new owner-only file in the work folder and returns it. The database is first copied with SQLite's online
    /// backup into the work folder (owner-only, deleted again at the end), so the archive is one consistent moment.
    /// </summary>
    public static async Task<(string Path, BackupManifest Manifest)> CreateAsync(
        string databasePath, string dataPath, string passphrase, bool includeKeyRing, TimeProvider time, CancellationToken cancellationToken,
        int iterations = BackupCrypto.DefaultIterations)
    {
        var work = BackupFolders.Work(dataPath);
        var snapshot = Path.Combine(work, $"snapshot-{Guid.NewGuid():N}.db");
        var archive = Path.Combine(work, $"export-{Guid.NewGuid():N}{Extension}");
        try
        {
            await BackupFolders.CreatePrivate(snapshot).DisposeAsync();
            await DatabaseBackups.BackUpAsync(databasePath, snapshot, time, cancellationToken);
            var manifest = new BackupManifest
            {
                Created = time.GetUtcNow().UtcDateTime,
                HomePortVersion = HomePortVersion.Text,
                Migration = DatabaseFacts.Read(snapshot).Latest ?? string.Empty,
            };

            await using (var output = BackupFolders.CreatePrivate(archive))
            {
                manifest = await BackupArchive.WriteAsync(output, passphrase, snapshot, BackupArchive.CollectFiles(dataPath, includeKeyRing), manifest,
                    cancellationToken, iterations);
            }

            return (archive, manifest);
        }
        catch
        {
            BackupFolders.TryDelete(archive);
            throw;
        }
        finally
        {
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            {
                BackupFolders.TryDelete(snapshot + suffix);
            }
        }
    }

    /// <summary>The name the browser saves it as: <c>homeport-backup-20261219-153000.hpbackup</c> (UTC).</summary>
    public static string FileName(DateTime created) =>
        $"homeport-backup-{created.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}{Extension}";

    /// <summary>Why a passphrase can't be used, or null.</summary>
    public static string? CheckPassphrase(string? passphrase, string? confirmation) =>
        string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < MinPassphraseLength
            ? $"Use a passphrase of at least {MinPassphraseLength} characters."
            : confirmation is not null && !string.Equals(passphrase, confirmation, StringComparison.Ordinal)
                ? "The two passphrases aren't the same."
                : null;
}
