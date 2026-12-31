using System.Collections.Concurrent;

namespace HomePort.Web.Backups;

/// <summary>
/// One restore in progress on the admin page: the uploaded archive (still encrypted), or a copy of a backup in the list,
/// and, once it was checked, the files from it, in an owner-only folder <c>backup-work/upload-&lt;id&gt;</c>. It can be the whole
/// database, unencrypted, so it never outlives the page: the page disposes it when it goes away (every step works inside
/// <see cref="Use"/>, so one that still runs deletes it as it ends), <see cref="DeleteAbandoned"/> does after
/// <see cref="MaxIdle"/> without a step, and every start deletes what a crash left. Staging moves the files out.
/// </summary>
internal sealed class RestoreUpload : IDisposable
{
    public const long MaxArchiveBytes = 512L * 1024 * 1024;

    /// <summary>How long it stays without a step while its page is open.</summary>
    public static readonly TimeSpan MaxIdle = TimeSpan.FromHours(1);

    private static readonly ConcurrentDictionary<string, RestoreUpload> Held = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private DateTime _lastUsed;
    private int _uses;

    public RestoreUpload(string dataPath, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _lastUsed = _time.GetUtcNow().UtcDateTime;
        Folder = Path.Combine(BackupFolders.Work(dataPath), $"upload-{Guid.NewGuid():N}");
        // Held before it exists, so the clean-up never takes it for one nobody holds.
        Held[Folder] = this;
        Hosting.PrivateDirectory.Ensure(Folder);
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

    /// <summary>Its page is gone, or it was left alone too long: the files are deleted, or are as soon as a running step ends.</summary>
    public bool Ended { get; private set; }

    /// <summary>For one step: the files stay until it's disposed, and are deleted then if the page went meanwhile. Null when it has ended.</summary>
    public IDisposable? Use()
    {
        lock (_gate)
        {
            if (Ended)
            {
                return null;
            }

            _uses++;
            return new Step(this);
        }
    }

    /// <summary>Saves a new upload, replacing the previous one and anything taken from it.</summary>
    public async Task SaveAsync(Stream content, CancellationToken cancellationToken)
    {
        using var step = Use() ?? throw new IOException("The page of this upload is gone.");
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
        lock (_gate)
        {
            Ended = true;
            DeleteWhenUnused();
        }
    }

    /// <summary>Deletes the ones nobody holds (a crash left them) and those without a step for <see cref="MaxIdle"/>.</summary>
    public static void DeleteAbandoned(string dataPath, DateTime utcNow)
    {
        foreach (var folder in Directory.EnumerateDirectories(BackupFolders.Work(dataPath), "upload-*"))
        {
            if (Held.TryGetValue(Path.GetFullPath(folder), out var upload))
            {
                upload.EndIfIdle(utcNow);
            }
            else
            {
                BackupFolders.TryDelete(folder);
            }
        }
    }

    private void EndIfIdle(DateTime utcNow)
    {
        lock (_gate)
        {
            if (_uses == 0 && _lastUsed <= utcNow - MaxIdle)
            {
                Ended = true;
                DeleteWhenUnused();
            }
        }
    }

    private void EndStep()
    {
        lock (_gate)
        {
            _uses--;
            _lastUsed = _time.GetUtcNow().UtcDateTime;
            if (Ended)
            {
                DeleteWhenUnused();
            }
        }
    }

    // Not held any more, so if a file can't be deleted now, the next clean-up tries again.
    private void DeleteWhenUnused()
    {
        if (_uses == 0)
        {
            BackupFolders.TryDelete(Folder);
            Held.TryRemove(Folder, out _);
        }
    }

    private sealed class Step(RestoreUpload upload) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                upload.EndStep();
            }
        }
    }
}
