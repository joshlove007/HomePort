using System.Collections.Concurrent;
using HomePort.Web.Hosting;

namespace HomePort.Web.Backups;

/// <summary>
/// Where backup and restore work happens in the data folder, all owner-only (mode 700 on Linux):
/// <c>backup-work/</c> for exports waiting to be downloaded and uploaded archives being checked,
/// <c>restore-pending/</c> for a restore staged for the next start, and <c>restore-previous/</c> for the files a restore
/// replaced.
/// </summary>
internal static class BackupFolders
{
    public const string WorkFolderName = "backup-work";
    public const string PendingFolderName = "restore-pending";
    public const string PreviousFolderName = "restore-previous";

    // Prefixes of the work folder's scratch entries: throwaway key rings (plaintext archive keys), rehearsal copies and
    // export snapshots (plaintext databases). Uploads (upload-*) have their own lease, exports (export-*) their tickets.
    private static readonly string[] ScratchPrefixes = ["keyring-", "rehearsal-", "snapshot-"];

    // Scratch entries an operation of this process is using right now.
    private static readonly ConcurrentDictionary<string, byte> InUse = new(StringComparer.Ordinal);

    public static string Work(string dataPath) => PrivateDirectory.Ensure(Path.Combine(dataPath, WorkFolderName)).FullName;

    /// <summary>
    /// A new scratch path in the work folder (<paramref name="prefix"/> is one of the swept ones), marked in use before
    /// anything is created there, so <see cref="DeleteAbandoned"/> never takes it. Give it back with <see cref="Release"/>.
    /// </summary>
    public static string Claim(string dataPath, string prefix, string suffix = "")
    {
        var path = Path.Combine(Work(dataPath), $"{prefix}{Guid.NewGuid():N}{suffix}");
        InUse[path] = 0;
        return path;
    }

    /// <summary>Deletes a claimed scratch path (and the given extra files beside it) and lets go of it.</summary>
    public static void Release(string path, params string[] alsoSuffixes)
    {
        TryDelete(path);
        foreach (var suffix in alsoSuffixes)
        {
            TryDelete(path + suffix);
        }

        InUse.TryRemove(path, out _);
    }

    /// <summary>
    /// Deletes scratch entries no operation of this process is using: left behind by a crash or a stop part way. Only
    /// this process works in the folder, so anything unclaimed is abandoned. Returns how many it deleted.
    /// </summary>
    public static int DeleteAbandoned(string dataPath)
    {
        var folder = Path.Combine(dataPath, WorkFolderName);
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            var name = Path.GetFileName(entry);
            if (ScratchPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) &&
                !InUse.Keys.Any(claimed => entry.StartsWith(claimed, StringComparison.Ordinal)))
            {
                TryDelete(entry);
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>A new file only the app's own user can read, created empty before anything is written to it.</summary>
    public static FileStream CreatePrivate(string path)
    {
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, create);
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
