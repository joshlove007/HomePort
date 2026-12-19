using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>The note a staged restore leaves in <c>restore-pending/restore.json</c>. No secrets.</summary>
internal sealed record PendingRestoreMarker(
    DateTime Staged, int? StagedById, string? StagedBy, DateTime ArchiveCreated, string? Migration, string? HomePortVersion, bool IncludesKeyRing);

/// <summary>What the last start did with a staged restore.</summary>
internal sealed record RestoreOutcome(PendingRestoreMarker? Marker, bool Applied, string? SafetyBackup, string? Problem, IReadOnlyList<string> Warnings);

/// <summary>The outcome of this start's restore, for the admin page and the audit entry written once the database is up.</summary>
internal sealed class RestoreOutcomes
{
    public RestoreOutcome? Last { get; set; }
}

/// <summary>
/// The last step of a restore: staged while HomePort runs, applied at the next start before the database is opened
/// (Program.cs runs <see cref="BackupSetup.ApplyPendingRestoreAsync"/> before migrations). The live database is never
/// replaced while anything has it open.
/// </summary>
internal static partial class PendingRestore
{
    public const string MarkerName = "restore.json";
    public const string FailedMarkerName = "restore.failed.json";
    private const int PreviousKept = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] DatabaseFiles = ["", "-wal", "-shm", "-journal"];
    private static readonly string[] AlertStateFiles = [SecurityAlertState.FileName, SecurityAlertState.FileName + ".tmp"];

    // Sign-ins don't survive a restore: an old copy would bring back sessions and links that were ended since.
    private static readonly string[] ClearedTables = ["Sessions", "AccountTokens", "GateHandshakeCodes"];

    public static string Folder(string dataPath) => Path.Combine(dataPath, BackupFolders.PendingFolderName);

    /// <summary>The staged restore, or null when there is none.</summary>
    public static PendingRestoreMarker? Read(string dataPath)
    {
        var path = Path.Combine(Folder(dataPath), MarkerName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PendingRestoreMarker>(File.ReadAllBytes(path), Json) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves the checked files of <paramref name="upload"/> to <c>restore-pending/files</c> and writes the marker last,
    /// so a half-staged restore is never applied. Replaces a restore staged before.
    /// </summary>
    public static PendingRestoreMarker Stage(RestoreUpload upload, string dataPath, int? userId, string? username, TimeProvider time)
    {
        if (upload.Preview is not { CanRestore: true } preview || upload.Rehearsal is not { Passed: true })
        {
            throw new InvalidOperationException("Only an archive whose rehearsal passed can be staged.");
        }

        Cancel(dataPath);
        var folder = PrivateDirectory.Ensure(Folder(dataPath)).FullName;
        Directory.Move(upload.ExtractedPath, Path.Combine(folder, "files"));
        upload.Reset();

        var marker = new PendingRestoreMarker(time.GetUtcNow().UtcDateTime, userId, username, preview.Created, preview.Migration, preview.HomePortVersion,
            preview.IncludesKeyRing);
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        using (var file = BackupFolders.CreatePrivate(temporary))
        {
            JsonSerializer.Serialize(file, marker, Json);
        }

        File.Move(temporary, Path.Combine(folder, MarkerName));
        return marker;
    }

    /// <summary>Drops a staged restore. True when there was one.</summary>
    public static bool Cancel(string dataPath)
    {
        var folder = Folder(dataPath);
        if (!Directory.Exists(folder))
        {
            return false;
        }

        var staged = File.Exists(Path.Combine(folder, MarkerName));
        Directory.Delete(folder, recursive: true);
        return staged;
    }

    /// <summary>
    /// Applies a staged restore, if there is one: a copy of the current database goes to <c>backups/</c>, the current
    /// database, images and certificates move to <c>restore-previous/&lt;time&gt;/</c>, the staged ones take their
    /// place, and the archive's Data Protection keys join the key ring (none are removed, so the safety copy's secrets
    /// stay readable), and the security alerts checkpoint moves aside too. A failure before the database was swapped
    /// leaves everything as it was and the marker renamed to <see cref="FailedMarkerName"/>; if the old database can't
    /// even be put back, startup stops rather than run on an empty one.
    /// </summary>
    public static async Task<RestoreOutcome?> ApplyAsync(string dataPath, TimeProvider time, ILogger logger)
    {
        var folder = Folder(dataPath);
        var markerPath = Path.Combine(folder, MarkerName);
        if (!File.Exists(markerPath))
        {
            // Left by a staging that didn't finish; a failed restore stays for a look.
            if (Directory.Exists(folder) && !File.Exists(Path.Combine(folder, FailedMarkerName)))
            {
                BackupFolders.TryDelete(folder);
            }

            return null;
        }

        var marker = Read(dataPath);
        var files = Path.Combine(folder, "files");
        var staged = Path.Combine(files, BackupArchive.DatabasePath.Replace('/', Path.DirectorySeparatorChar));
        var live = Path.Combine(dataPath, DatabaseSetup.DatabaseFileName);
        var liveExisted = File.Exists(live);
        var previous = PreviousFolder(dataPath, time);
        string? safetyCopy = null;
        try
        {
            if (marker is null || !File.Exists(staged))
            {
                throw new InvalidDataException("The staged restore is incomplete.");
            }

            ClearSignIns(staged);
            if (liveExisted && new FileInfo(live).Length > 0)
            {
                safetyCopy = (await DatabaseBackups.CreateAsync(live, time, BackupNote.BeforeRestore, CancellationToken.None)).Name;
            }

            SwapDatabase(live, staged, previous);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            if (liveExisted && !File.Exists(live))
            {
                throw new InvalidOperationException(
                    $"A restore failed and HomePort couldn't put its database back. The old database is in {previous}; copy it to {live}.", exception);
            }

            LogFailed(logger, exception);
            TryMove(markerPath, Path.Combine(folder, FailedMarkerName));
            return new RestoreOutcome(marker, Applied: false, safetyCopy, "The restore couldn't be applied, so nothing changed. The details are in HomePort's log.", []);
        }

        var warnings = new List<string>();
        foreach (var relative in BackupArchive.FileFolders)
        {
            ReplaceFolder(dataPath, files, previous, relative, warnings);
        }

        MergeKeyRing(dataPath, files, previous, warnings);
        SetAlertStateAside(dataPath, previous, warnings);
        foreach (var warning in warnings)
        {
            LogWarning(logger, warning);
        }

        BackupFolders.TryDelete(folder);
        PrunePrevious(dataPath);
        LogApplied(logger, marker!.ArchiveCreated, safetyCopy ?? "none");
        return new RestoreOutcome(marker, Applied: true, safetyCopy, null, warnings);
    }

    private static string PreviousFolder(string dataPath, TimeProvider time)
    {
        var root = PrivateDirectory.Ensure(Path.Combine(dataPath, BackupFolders.PreviousFolderName)).FullName;
        var stamp = time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(path); n++)
        {
            path = Path.Combine(root, $"{stamp}-{n.ToString(CultureInfo.InvariantCulture)}");
        }

        return PrivateDirectory.Ensure(path).FullName;
    }

    private static void ClearSignIns(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in ClearedTables.Where(tables.Contains))
        {
            using var command = connection.CreateCommand();

            // The name is one of ClearedTables, never input.
            command.CommandText = $"DELETE FROM \"{table}\"";
            command.ExecuteNonQuery();
        }
    }

    // The old database and its WAL/journal move together (a stale WAL beside the new file would corrupt it).
    private static void SwapDatabase(string live, string staged, string previous)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var suffix in DatabaseFiles)
            {
                if (File.Exists(live + suffix))
                {
                    var target = Path.Combine(previous, DatabaseSetup.DatabaseFileName + suffix);
                    File.Move(live + suffix, target);
                    moved.Add((live + suffix, target));
                }
            }

            File.Move(staged, live);
        }
        catch
        {
            foreach (var (from, to) in Enumerable.Reverse(moved))
            {
                TryMove(to, from);
            }

            throw;
        }
    }

    private static void ReplaceFolder(string dataPath, string files, string previous, string relative, List<string> warnings)
    {
        var native = relative.Replace('/', Path.DirectorySeparatorChar);
        var current = Path.Combine(dataPath, native);
        var restored = Path.Combine(files, native);
        try
        {
            if (Directory.Exists(current))
            {
                var aside = Path.Combine(previous, native);
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                Directory.Move(current, aside);
            }

            if (Directory.Exists(restored))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(current)!);
                Directory.Move(restored, current);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"The files in {relative} couldn't be restored; the ones from before the restore are in {BackupFolders.PreviousFolderName}.");
        }
    }

    // The security alerts watcher's checkpoint belongs to the database that was replaced: its audit cursor can be past
    // the restored log's end (new entries would be skipped until the ids caught up) and its snapshots of admins and
    // settings describe the old data. Without it the watcher takes a fresh baseline from the restored database.
    private static void SetAlertStateAside(string dataPath, string previous, List<string> warnings)
    {
        try
        {
            foreach (var name in AlertStateFiles)
            {
                if (File.Exists(Path.Combine(dataPath, name)))
                {
                    File.Move(Path.Combine(dataPath, name), Path.Combine(previous, name), overwrite: true);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"The security alerts checkpoint ({SecurityAlertState.FileName}) couldn't be moved aside; delete it so alerts start afresh.");
        }
    }

    private static void MergeKeyRing(string dataPath, string files, string previous, List<string> warnings)
    {
        var restored = Path.Combine(files, "keys");
        if (!Directory.Exists(restored))
        {
            return;
        }

        var keys = PrivateDirectory.Ensure(Path.Combine(dataPath, "keys")).FullName;
        try
        {
            foreach (var file in Directory.EnumerateFiles(restored))
            {
                var name = Path.GetFileName(file);
                var target = Path.Combine(keys, name);
                if (name.StartsWith("key-", StringComparison.Ordinal))
                {
                    // Same name, same key: Data Protection names keys by their id.
                    if (!File.Exists(target))
                    {
                        File.Move(file, target);
                    }

                    continue;
                }

                if (File.Exists(target))
                {
                    File.Move(target, Path.Combine(PrivateDirectory.Ensure(Path.Combine(previous, "keys")).FullName, name));
                }

                File.Move(file, target);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            warnings.Add("Not every key from the archive could be added to the key ring; some secrets may have to be entered again.");
        }
    }

    private static void PrunePrevious(string dataPath)
    {
        var root = new DirectoryInfo(Path.Combine(dataPath, BackupFolders.PreviousFolderName));
        if (!root.Exists)
        {
            return;
        }

        foreach (var old in root.EnumerateDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(PreviousKept))
        {
            BackupFolders.TryDelete(old.FullName);
        }
    }

    private static void TryMove(string from, string to)
    {
        try
        {
            if (File.Exists(from))
            {
                File.Move(from, to, overwrite: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(EventId = 1900, Level = LogLevel.Warning, Message = "Restored from the archive made {Created:u}; the database before it was copied to backups/{Backup}")]
    private static partial void LogApplied(ILogger logger, DateTime created, string backup);

    [LoggerMessage(EventId = 1901, Level = LogLevel.Error, Message = "The staged restore couldn't be applied; HomePort starts with the database it had")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1902, Level = LogLevel.Warning, Message = "Restore: {Warning}")]
    private static partial void LogWarning(ILogger logger, string warning);
}
