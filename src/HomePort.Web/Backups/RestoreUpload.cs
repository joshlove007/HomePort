using System.Collections.Concurrent;

namespace HomePort.Web.Backups;

/// <summary>
/// One restore in progress on the admin page: the uploaded archive (still encrypted), or a copy of a backup in the list,
/// and, once it was checked, the files from it, in an owner-only folder <c>backup-work/upload-&lt;id&gt;</c>. The page holds it while it
/// is open (a lease, so the clean-up of abandoned uploads leaves it alone) and deletes it when it goes away; staging the
/// restore moves the files out.
/// </summary>
internal sealed class RestoreUpload : IDisposable
{
    public const long MaxArchiveBytes = 512L * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, byte> Leased = new(StringComparer.Ordinal);

    public RestoreUpload(string dataPath)
    {
        Folder = Path.Combine(BackupFolders.Work(dataPath), $"upload-{Guid.NewGuid():N}");
        Hosting.PrivateDirectory.Ensure(Folder);
        Leased[Folder] = 0;
    }

    public string Folder { get; }

    public string ArchivePath => Path.Combine(Folder, "archive" + BackupExport.Extension);

    public string ExtractedPath => Path.Combine(Folder, "extracted");

    public bool HasArchive => File.Exists(ArchivePath);

    /// <summary>The backup from the list this restores (RestoreChecks.OpenBackup), or null for an uploaded archive.</summary>
    public string? Backup { get; set; }

    /// <summary>Set once the archive was opened and checked; the files are in <see cref="ExtractedPath"/>.</summary>
    public RestorePreview? Preview { get; set; }

    /// <summary>Set by a rehearsal; a restore can only be staged after one that passed.</summary>
    public RehearsalReport? Rehearsal { get; set; }

    /// <summary>Saves a new upload, replacing the previous one and anything taken from it.</summary>
    public async Task SaveAsync(Stream content, CancellationToken cancellationToken)
    {
        Reset();
        BackupFolders.TryDelete(ArchivePath);
        await using var file = BackupFolders.CreatePrivate(ArchivePath);
        await new LimitedReadStream(content, MaxArchiveBytes).CopyToAsync(file, cancellationToken);
    }

    /// <summary>Forgets what was read from the archive (the archive itself stays).</summary>
    public void Reset()
    {
        Preview = null;
        Rehearsal = null;
        Backup = null;
        BackupFolders.TryDelete(ExtractedPath);
    }

    public void Dispose()
    {
        BackupFolders.TryDelete(Folder);
        Leased.TryRemove(Folder, out _);
    }

    /// <summary>Removes uploads older than an hour that no open page holds.</summary>
    public static void DeleteAbandoned(string dataPath, DateTime utcNow)
    {
        foreach (var folder in Directory.EnumerateDirectories(BackupFolders.Work(dataPath), "upload-*"))
        {
            if (!Leased.ContainsKey(Path.GetFullPath(folder)) && Directory.GetLastWriteTimeUtc(folder) < utcNow.AddHours(-1))
            {
                BackupFolders.TryDelete(folder);
            }
        }
    }
}
