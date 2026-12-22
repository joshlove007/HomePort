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
    /// <remarks>
    /// An export this install couldn't restore is refused with <see cref="BackupArchiveException"/> (a message that says
    /// what to do) rather than offered: more files than a restore accepts, more than it unpacks, a file list longer than
    /// it reads, or a file larger than it takes as an upload. So is one whose images changed under it (try again). The
    /// limits are parameters for tests only.
    /// </remarks>
    public static async Task<(string Path, BackupManifest Manifest)> CreateAsync(
        string databasePath, string dataPath, string passphrase, bool includeKeyRing, TimeProvider time, CancellationToken cancellationToken,
        int iterations = BackupCrypto.DefaultIterations, int maxEntries = BackupArchive.MaxEntries, long maxBytes = BackupArchive.MaxExtractedBytes,
        long maxArchiveBytes = RestoreUpload.MaxArchiveBytes, int maxManifestBytes = BackupArchive.MaxManifestBytes)
    {
        var snapshot = BackupFolders.Claim(dataPath, "snapshot-", ".db");
        var archive = Path.Combine(BackupFolders.Work(dataPath), $"export-{Guid.NewGuid():N}{Extension}");
        try
        {
            // Listed before the snapshot as well as after: a file gone in between (a sign-in background removed, say)
            // may still be named in the snapshot, and the restore would then replace the folder without it.
            var before = BackupArchive.CollectFiles(dataPath, includeKeyRing);
            await BackupFolders.CreatePrivate(snapshot).DisposeAsync();
            await DatabaseBackups.BackUpAsync(databasePath, snapshot, time, cancellationToken);
            var manifest = new BackupManifest
            {
                Created = time.GetUtcNow().UtcDateTime,
                HomePortVersion = HomePortVersion.Text,
                Migration = DatabaseFacts.Read(snapshot).Latest ?? string.Empty,
            };

            var files = BackupArchive.CollectFiles(dataPath, includeKeyRing);
            if (before.Select(f => f.Entry).Except(files.Select(f => f.Entry), StringComparer.Ordinal).Any())
            {
                throw new BackupArchiveException("An image or certificate was removed while the export was being made, so it could be missing a file it needs. Try again.");
            }

            // The database, the files and the manifest each count as one entry.
            if (files.Count + 2 > maxEntries)
            {
                throw new BackupArchiveException(
                    $"This export would hold {files.Count + 2:N0} files, but a restore accepts at most {maxEntries:N0}. Delete unused tab images or profile pictures and try again.");
            }

            // A first look; the writer checks again with the real sizes and the manifest.
            var bytes = new FileInfo(snapshot).Length + files.Sum(file => new FileInfo(file.Source).Length);
            if (bytes > maxBytes)
            {
                throw BackupArchive.TooLarge(bytes, maxBytes);
            }

            await using (var output = BackupFolders.CreatePrivate(archive))
            {
                manifest = await BackupArchive.WriteAsync(output, passphrase, snapshot, files, manifest, cancellationToken, iterations, maxBytes, maxManifestBytes);
            }

            var size = new FileInfo(archive).Length;
            if (size > maxArchiveBytes)
            {
                throw new BackupArchiveException(
                    $"This export is {Components.Shared.DropZone.FormatSize(size)}, but a restore takes uploads of at most {Components.Shared.DropZone.FormatSize(maxArchiveBytes)}. Delete unused images, or old audit entries (shorter audit retention), and try again.");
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
            BackupFolders.Release(snapshot, "-journal", "-wal", "-shm");
        }
    }

    /// <summary>The name the browser saves it as: <c>homeport-backup-20261219-153000.hpbackup</c> (UTC).</summary>
    public static string FileName(DateTime created) =>
        $"homeport-backup-{created.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}{Extension}";

    /// <summary>Why a passphrase can't be used, or null.</summary>
    public static string? CheckPassphrase(string? passphrase, string? confirmation) =>
        string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < MinPassphraseLength
            ? $"Use a passphrase of at least {MinPassphraseLength} characters."
            : !string.Equals(passphrase, confirmation, StringComparison.Ordinal)
                ? "The two passphrases aren't the same."
                : null;
}
