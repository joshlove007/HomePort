using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>How far applying a restore got; each step is recorded in the marker as soon as it's done.</summary>
internal enum RestoreStep
{
    Staged,

    /// <summary>The safety copy is in <c>backups/</c>; the live database may be half moved aside.</summary>
    Copied,
    Swapped,
    FilesMoved,
    SecretsReprotected,
    AlertsReset,

    /// <summary>In the restored audit log; only the clean-up is left.</summary>
    Audited,
}

/// <summary>
/// The note a staged restore leaves in <c>restore-pending/restore.json</c>, and how far applying it got. No secrets.
/// <see cref="Previous"/> is the folder under <c>restore-previous/</c> that this restore moves the replaced files to;
/// <see cref="RestoreId"/> names this restore in its audit entry, so a start after a crash doesn't write it twice;
/// <see cref="Warnings"/> are what the steps so far reported (names of unreadable secrets, never values);
/// <see cref="Backup"/> is the backup from the list it restores, null for an uploaded archive.
/// </summary>
internal sealed record PendingRestoreMarker(
    DateTime Staged, int? StagedById, string? StagedBy, DateTime ArchiveCreated, string? Migration, string? HomePortVersion, bool IncludesKeyRing,
    RestoreStep Step = RestoreStep.Staged, string? SafetyBackup = null, string? Previous = null, string? RestoreId = null,
    IReadOnlyList<string>? Warnings = null, string? Backup = null);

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

    // Sign-ins don't survive a restore: an old copy would bring back sessions and links that were ended since. Neither do
    // config plans (an old copy could turn an applied plan back into an approved one and apply it twice, against a
    // state it wasn't approved for) or stored idempotent answers (they describe changes the restore undid). The account
    // identifier index is rebuilt from the restored accounts at the next start (UserIdentifier.FillAsync), so it can't
    // disagree with them.
    private static readonly string[] ClearedTables = ["Sessions", "AccountTokens", "GateHandshakeCodes", "AgentPlans", "IdempotencyKeys", "UserIdentifiers"];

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

    /// <summary>The restore the next start does, or null. One this start applied keeps its marker until it's in the audit log; that one isn't waiting.</summary>
    public static PendingRestoreMarker? Waiting(string dataPath) => Read(dataPath) is { Step: RestoreStep.Staged } staged ? staged : null;

    /// <summary>Tells one staged restore from another, so a yes only counts for the one that was named; null for none.</summary>
    public static string? KeyOf(PendingRestoreMarker? staged) => staged is null ? null : staged.RestoreId ?? staged.Staged.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>"backup homeport-….db, staged by ann (2026-12-31 08:00 UTC)", for the questions before a restart and before another restore.</summary>
    public static string Describe(PendingRestoreMarker staged) =>
        $"{(staged.Backup is { } backup ? $"backup {backup}" : $"an archive made {Utc(staged.ArchiveCreated)}")}, staged by {staged.StagedBy ?? "an admin"} ({Utc(staged.Staged)})";

    private static string Utc(DateTime time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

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

        var backup = upload.Backup;
        Cancel(dataPath);
        var folder = PrivateDirectory.Ensure(Folder(dataPath)).FullName;
        var files = Path.Combine(folder, "files");
        Directory.Move(upload.ExtractedPath, files);
        upload.Reset();

        // Every folder an archive carries is there, empty when the archive had none: the restore replaces it either way,
        // and a folder that's gone means it was moved in already. A backup from the list never had them, so none is there
        // and this server keeps its own images and certificates.
        foreach (var relative in backup is null ? BackupArchive.FileFolders : [])
        {
            PrivateDirectory.Ensure(Path.Combine(files, relative.Replace('/', Path.DirectorySeparatorChar)));
        }

        var marker = new PendingRestoreMarker(time.GetUtcNow().UtcDateTime, userId, username, preview.Created, preview.Migration, preview.HomePortVersion,
            preview.IncludesKeyRing, RestoreId: Guid.NewGuid().ToString("N"), Backup: backup);
        Write(folder, marker);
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
    /// place, the stored secrets and the Entra certificate are re-protected with the live key ring (read with the
    /// archive's own keys where needed, which never join the live ring: <see cref="ArchiveSecrets"/>), and the security
    /// alerts checkpoint moves aside too. Each step is recorded in the marker as soon as it's done
    /// (<see cref="RestoreStep"/>), so a start after a crash carries on where the last one stopped; the marker goes once
    /// the restore is in the audit log (<see cref="Complete"/>). A failure before the database was swapped leaves
    /// everything as it was and the marker renamed to <see cref="FailedMarkerName"/>; if the old database (or its WAL or
    /// journal) can't even be put back, startup stops rather than run on an empty or incomplete one.
    /// </summary>
    /// <param name="protection">The app's Data Protection, which re-protects what the archive's keys protected.</param>
    /// <param name="stopAfter">Tests only: return right after recording this step, as a crash would (<see cref="RestoreStep.Staged"/>: just before the next one is recorded).</param>
    public static async Task<RestoreOutcome?> ApplyAsync(
        string dataPath, TimeProvider time, ILogger logger, IDataProtectionProvider? protection, RestoreStep? stopAfter = null)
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
        if (marker is { RestoreId: null })
        {
            marker = marker with { RestoreId = Guid.NewGuid().ToString("N") };
        }

        if (marker is { Step: RestoreStep.Audited })
        {
            // Finished; only the clean-up didn't happen.
            BackupFolders.TryDelete(folder);
            return null;
        }

        var files = Path.Combine(folder, "files");
        var staged = Path.Combine(files, BackupArchive.DatabasePath.Replace('/', Path.DirectorySeparatorChar));
        var live = Path.Combine(dataPath, DatabaseSetup.DatabaseFileName);
        var previous = PreviousFolder(dataPath, marker?.Previous, time);
        var setAside = Path.Combine(previous, DatabaseSetup.DatabaseFileName);
        if (marker is null || marker.Step < RestoreStep.Swapped)
        {
            var liveExisted = File.Exists(live);
            try
            {
                if (marker is null)
                {
                    throw new InvalidDataException("The staged restore's marker can't be read.");
                }

                if (!File.Exists(staged))
                {
                    // The swap finished just before a crash, before it could be recorded.
                    if (marker.Step != RestoreStep.Copied || !File.Exists(live) || !File.Exists(setAside))
                    {
                        throw new InvalidDataException("The staged restore is incomplete.");
                    }
                }
                else
                {
                    if (marker.Step < RestoreStep.Copied)
                    {
                        // Noted as the one to keep only once the swap is done: until then it's an ordinary backup, and it
                        // stays one if the restore isn't applied.
                        var codesCleared = ClearSignIns(staged);
                        var replacesDatabase = liveExisted && new FileInfo(live).Length > 0;
                        var safetyCopy = replacesDatabase
                            ? (await DatabaseBackups.CreateAsync(live, time, BackupNote.BeforeFailedRestore, CancellationToken.None)).Name
                            : null;
                        var addressNote = KeepAddress(staged, liveExisted ? live : null);
                        var tokens = RestoredTokens.Plan.Make(staged, replacesDatabase ? live : null, dataPath, Path.Combine(files, "keys"));

                        // The warnings are kept before the tokens change: after a crash in between, the next start finds
                        // nothing left to revoke, and nobody would hear of it.
                        string?[] found = [codesCleared > 0 ? RecoveryCodesCleared(codesCleared) : null, addressNote, tokens.Warning, KeepConfirming(staged, liveExisted ? live : null)];
                        ForgetConnectionTimes(staged);
                        marker = marker with { Warnings = [.. (marker.Warnings ?? []).Union(found.OfType<string>(), StringComparer.Ordinal)] };
                        Write(folder, marker);
                        tokens.Apply(staged, time.GetUtcNow().UtcDateTime);
                        if (stopAfter == RestoreStep.Staged)
                        {
                            return null;
                        }

                        marker = marker with { Step = RestoreStep.Copied, SafetyBackup = safetyCopy, Previous = Path.GetFileName(previous) };
                        Write(folder, marker);
                        if (stopAfter == RestoreStep.Copied)
                        {
                            return null;
                        }
                    }

                    SwapDatabase(live, staged, previous);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                // Never start on an empty database while the real one is set aside.
                if (!File.Exists(live) && (liveExisted || File.Exists(setAside)))
                {
                    throw new InvalidOperationException(
                        $"A restore failed and HomePort couldn't put its database back. The old database is in {previous}; copy it to {live}.", exception);
                }

                LogFailed(logger, exception);

                // The marker has to go, or a later start would try again without a fresh safety copy, after the
                // retention may have pruned this one (it's an ordinary backup while the restore isn't applied).
                try
                {
                    File.Move(markerPath, Path.Combine(folder, FailedMarkerName), overwrite: true);
                }
                catch (Exception renaming) when (renaming is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(
                        $"A restore failed and nothing changed, but HomePort couldn't mark it as failed, so it didn't start rather than retry it " +
                        $"later. Delete {markerPath} (or the whole {folder} folder) and start HomePort again.", renaming);
                }
                return new RestoreOutcome(marker, Applied: false, marker?.SafetyBackup,
                    "The restore couldn't be applied, so nothing changed. The details are in HomePort's log.", []);
            }

            marker = Record(folder, marker, RestoreStep.Swapped, logger);
        }

        if (stopAfter == marker.Step)
        {
            return null;
        }

        // The restored database is in place, so the safety copy is now the way back from a restore that happened: noted so,
        // the retention spares it. Done on every start until the restore is finished, so a crash can't skip it.
        if (marker.SafetyBackup is { } safetyBackup)
        {
            try
            {
                MarkSafetyCopy(dataPath, safetyBackup);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Stopped(logger, folder, $"noting {safetyBackup} as the safety copy to keep", exception);
            }
        }

        // From here on the database is the restored one: a step that fails stops startup, with its step not recorded
        // and the staged files kept, so the next start tries it again. Warnings travel in the marker.
        var warnings = new List<string>(marker.Warnings ?? []);
        if (marker.Step < RestoreStep.FilesMoved)
        {
            try
            {
                foreach (var relative in BackupArchive.FileFolders)
                {
                    ReplaceFolder(dataPath, files, previous, relative);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Stopped(logger, folder, "moving the restored images and certificates into place", exception);
            }

            marker = Record(folder, marker with { Warnings = [.. warnings] }, RestoreStep.FilesMoved, logger);
            if (stopAfter == marker.Step)
            {
                return null;
            }
        }

        if (marker.Step < RestoreStep.SecretsReprotected && protection is not null)
        {
            try
            {
                Reprotect(dataPath, files, previous, protection, warnings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or CryptographicException)
            {
                throw Stopped(logger, folder, "protecting the restored secrets with this server's keys", exception);
            }

            marker = Record(folder, marker with { Warnings = [.. warnings] }, RestoreStep.SecretsReprotected, logger);
            if (stopAfter == marker.Step)
            {
                return null;
            }
        }

        if (marker.Step < RestoreStep.AlertsReset)
        {
            try
            {
                SetAlertStateAside(dataPath, previous);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw Stopped(logger, folder, $"moving the security alerts checkpoint ({SecurityAlertState.FileName}) aside", exception);
            }

            marker = Record(folder, marker with { Warnings = [.. warnings] }, RestoreStep.AlertsReset, logger);
        }

        // Nothing in it is needed any more, and it may hold plaintext keys.
        BackupFolders.TryDelete(files);
        foreach (var warning in warnings)
        {
            LogWarning(logger, warning);
        }

        PrunePrevious(dataPath);
        LogApplied(logger, marker.ArchiveCreated, marker.SafetyBackup ?? "none");
        return new RestoreOutcome(marker, Applied: true, marker.SafetyBackup, null, warnings);
    }

    /// <summary>The restore is in the audit log: records that and removes what's left of it.</summary>
    public static void Complete(string dataPath, ILogger logger)
    {
        var folder = Folder(dataPath);
        if (Read(dataPath) is { } marker)
        {
            Record(folder, marker, RestoreStep.Audited, logger);
        }

        BackupFolders.TryDelete(folder);
    }

    // Written next to the marker and moved over it, so a crash leaves either the old step or the new one.
    private static void Write(string folder, PendingRestoreMarker marker)
    {
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        using (var file = BackupFolders.CreatePrivate(temporary))
        {
            JsonSerializer.Serialize(file, marker, Json);
        }

        File.Move(temporary, Path.Combine(folder, MarkerName), overwrite: true);
    }

    // After the swap a marker that can't be written only means a later start repeats steps, which are safe to repeat.
    private static PendingRestoreMarker Record(string folder, PendingRestoreMarker marker, RestoreStep step, ILogger logger)
    {
        marker = marker with { Step = step };
        try
        {
            Write(folder, marker);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogWarning(logger, $"the restore's progress ({step}) couldn't be recorded ({exception.GetType().Name})");
        }

        return marker;
    }

    private static string PreviousFolder(string dataPath, string? name, TimeProvider time)
    {
        var root = PrivateDirectory.Ensure(Path.Combine(dataPath, BackupFolders.PreviousFolderName)).FullName;
        if (name is not null && name == Path.GetFileName(name) && name is not ("." or ".."))
        {
            return PrivateDirectory.Ensure(Path.Combine(root, name)).FullName;
        }

        var stamp = time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(path); n++)
        {
            path = Path.Combine(root, $"{stamp}-{n.ToString(CultureInfo.InvariantCulture)}");
        }

        return PrivateDirectory.Ensure(path).FullName;
    }

    /// <summary>
    /// Empties the sign-in tables of a database about to be restored (<paramref name="databasePath"/>, not open
    /// anywhere else). HomePort's own schema has no triggers and no views, so every trigger in it came with the archive
    /// and goes first (a <c>BEFORE DELETE</c> trigger with <c>RAISE(IGNORE)</c> would turn the deletes into no-ops and
    /// bring old sessions and reset links back), and any view refuses the archive (a <c>Sessions</c> view would be read
    /// in place of the table). Names are compared the way SQLite resolves them, without case, and the delete and the
    /// check use each table's own name. Throws <see cref="InvalidDataException"/> when a trigger stays, a view is there
    /// or a row survives, so the restore is refused before the swap. It also clears two-factor recovery codes (codes
    /// used since the export would work again), leaving two-factor sign-in on, and returns how many accounts had them.
    /// </summary>
    internal static int ClearSignIns(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        foreach (var (_, trigger) in SchemaObjects(connection).Where(o => o.Type == "trigger"))
        {
            using var drop = connection.CreateCommand();

            // A name from the archive, quoted as an identifier ("" escapes a quote inside it).
            drop.CommandText = $"DROP TRIGGER {Quote(trigger)}";
            drop.ExecuteNonQuery();
        }

        var objects = SchemaObjects(connection);
        if (objects.Any(o => o.Type == "trigger"))
        {
            throw new InvalidDataException("The archive's database has triggers that couldn't be removed; refused.");
        }

        if (objects.Any(o => o.Type == "view"))
        {
            throw new InvalidDataException("The archive's database has views, which HomePort's never has; refused.");
        }

        foreach (var cleared in ClearedTables)
        {
            var named = objects.Where(o => string.Equals(o.Name, cleared, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Any(o => o.Type != "table"))
            {
                throw new InvalidDataException($"In the archive's database, {cleared} isn't a table; refused.");
            }

            foreach (var (_, table) in named)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"DELETE FROM {Quote(table)}";
                command.ExecuteNonQuery();
                command.CommandText = $"SELECT COUNT(*) FROM {Quote(table)}";
                if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                {
                    throw new InvalidDataException($"The archive's database still has rows in {cleared} after clearing it; refused.");
                }
            }
        }

        ClearHighRiskTokens(connection, objects);
        ClearTokenTrust(connection, objects);
        EndEndlessTokens(connection, objects);
        return ClearRecoveryCodes(connection, objects);
    }

    /// <summary>
    /// This install keeps its own address settings, or the Compose values when it has none saved: the archive's may be
    /// another server's, and would lock everyone out. A change still waiting to be confirmed isn't kept, on either side.
    /// Returns which of the archive's address settings aren't restored, in words, or null when it has no others.
    /// </summary>
    internal static string? KeepAddress(string stagedPath, string? livePath)
    {
        string? json = null;
        string? https = null;
        if (livePath is not null && new FileInfo(livePath).Length > 0)
        {
            using var live = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = livePath, Pooling = false }.ToString());
            live.Open();
            using var read = live.CreateCommand();
            read.CommandText = "SELECT Json FROM Settings WHERE Name = $name";
            read.Parameters.AddWithValue("$name", Address.AddressSettings.Section);
            try
            {
                json = read.ExecuteScalar() as string;
                read.Parameters["$name"].Value = Https.HttpsSettings.Section;
                https = read.ExecuteScalar() as string;
            }
            catch (SqliteException)
            {
                // A damaged database is what a restore is for: the Compose values then.
            }
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = stagedPath, Pooling = false }.ToString());
        connection.Open();
        if (!HasSettings(connection))
        {
            return null;
        }

        using var archived = connection.CreateCommand();
        archived.CommandText = "SELECT Json FROM Settings WHERE Name = $name COLLATE NOCASE";
        archived.Parameters.AddWithValue("$name", Address.AddressSettings.Section);
        var (dropped, _) = Address.AddressSettings.Parse(archived.ExecuteScalar() as string);
        // What the archive had on trial in other sections goes back too: nothing would undo it any more.
        foreach (var before in dropped.Pending?.Sections ?? [])
        {
            using var back = connection.CreateCommand();
            back.CommandText = before.Json is null ? "DELETE FROM Settings WHERE Name = $name" : "UPDATE Settings SET Json = $json WHERE Name = $name";
            back.Parameters.AddWithValue("$name", before.Section);
            back.Parameters.AddWithValue("$json", (object?)before.Json ?? DBNull.Value);
            back.ExecuteNonQuery();
        }

        dropped.Undo();
        var (settings, readable) = Address.AddressSettings.Parse(json);
        // HomePort's own https goes with this server too: its ports, its address and the certificates in its tls folder.
        https = settings.Pending?.Sections.Find(section => section.Section == Https.HttpsSettings.Section) is { } tried ? tried.Json : https;
        KeepSection(connection, Https.HttpsSettings.Section, https);
        settings.Undo();
        var note = Address.AddressChanges.NotRestored(dropped.Saved, settings.Saved);
        KeepSection(connection, Address.AddressSettings.Section, json is null || !readable ? null : JsonSerializer.Serialize(settings, Json));
        return note;
    }

    /// <summary>
    /// A restore never loosens "Confirm it's you" (<see cref="Auth.StepUpSettings"/>): of each choice in the archive's database
    /// and the one at <paramref name="livePath"/> (null: none, so the defaults), the stronger stays. Returns what to say when
    /// that isn't the archive's.
    /// </summary>
    internal static string? KeepConfirming(string stagedPath, string? livePath)
    {
        Auth.StepUpSettings? now = null;
        if (livePath is not null && new FileInfo(livePath).Length > 0)
        {
            using var live = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = livePath, Pooling = false }.ToString());
            live.Open();
            try
            {
                now = ReadConfirming(live);
            }
            catch (SqliteException)
            {
                // A damaged database: the defaults then.
            }
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = stagedPath, Pooling = false }.ToString());
        connection.Open();
        if (!HasSettings(connection))
        {
            return null;
        }

        var archived = ReadConfirming(connection);
        var stronger = archived.StrongerOf(now ?? new Auth.StepUpSettings());
        if (stronger.Same(archived))
        {
            return null;
        }

        KeepSection(connection, Auth.StepUpSettings.Section, JsonSerializer.Serialize(stronger, Json));
        return "The backup asked less often to confirm it's you before sensitive changes. HomePort kept the stronger choices (Admin > Sign-in).";
    }

    private static Auth.StepUpSettings ReadConfirming(SqliteConnection connection)
    {
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT Json FROM Settings WHERE Name = $name COLLATE NOCASE";
        read.Parameters.AddWithValue("$name", Auth.StepUpSettings.Section);
        try
        {
            return read.ExecuteScalar() is string json && JsonSerializer.Deserialize<Auth.StepUpSettings>(json, Json) is { } settings ? settings.Copy() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>
    /// A restore can bring back another address or client for a provider, and that's a change like any other: without the
    /// archive's time it counts from the start that follows (<see cref="Auth.Oidc.OidcConnection"/>).
    /// </summary>
    internal static void ForgetConnectionTimes(string stagedPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = stagedPath, Pooling = false }.ToString());
        connection.Open();
        if (!HasSettings(connection))
        {
            return;
        }

        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE Settings SET Json = json_remove(Json, $path) WHERE Name LIKE 'oidc.%' AND json_valid(Json)";
        write.Parameters.AddWithValue("$path", "$." + Auth.Oidc.OidcConnection.Property);
        write.ExecuteNonQuery();
    }

    private static bool HasSettings(SqliteConnection connection) =>
        SchemaObjects(connection).Any(o => o.Type == "table" && string.Equals(o.Name, "Settings", StringComparison.OrdinalIgnoreCase));

    // The archive's section gives way to this one, or to none.
    private static void KeepSection(SqliteConnection connection, string name, string? json)
    {
        using var write = connection.CreateCommand();
        write.CommandText = "DELETE FROM Settings WHERE Name = $name COLLATE NOCASE";
        write.Parameters.AddWithValue("$name", name);
        write.ExecuteNonQuery();
        if (json is null)
        {
            return;
        }

        write.CommandText = "INSERT INTO Settings (Name, Json, Updated) VALUES ($name, $json, $updated)";
        write.Parameters.AddWithValue("$json", json);
        write.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
        write.ExecuteNonQuery();
    }

    /// <summary>
    /// Turns "apply without approval" off on the archive's API tokens: one turned off after the export would otherwise be
    /// on again. An Admin turns it back on with their code.
    /// </summary>
    private static void ClearTokenTrust(SqliteConnection connection, List<(string Type, string Name)> objects)
    {
        if (objects.FirstOrDefault(o => o.Type == "table" && string.Equals(o.Name, "ApiTokens", StringComparison.OrdinalIgnoreCase)) is not { Name: { } tokens })
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = 'TrustedSince' COLLATE NOCASE";
        command.Parameters.AddWithValue("$table", tokens);
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            return;
        }

        command.CommandText = $"UPDATE {Quote(tokens)} SET TrustedSince = NULL";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Gives the archive's API tokens that never expire an end date: on a new server, which can't know what was revoked
    /// after the export (<see cref="RestoredTokens"/>), one would otherwise work again for good. What still uses
    /// one has as long as a new service token gets, with the usual reminder before.
    /// </summary>
    private static void EndEndlessTokens(SqliteConnection connection, List<(string Type, string Name)> objects)
    {
        if (objects.FirstOrDefault(o => o.Type == "table" && string.Equals(o.Name, "ApiTokens", StringComparison.OrdinalIgnoreCase)) is not { Name: { } tokens })
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = 'Expires' COLLATE NOCASE";
        command.Parameters.AddWithValue("$table", tokens);
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            return;
        }

        command.Parameters.Clear();
        command.CommandText = $"UPDATE {Quote(tokens)} SET Expires = datetime('now', $days) WHERE Expires >= '9999'";
        command.Parameters.AddWithValue("$days", string.Create(CultureInfo.InvariantCulture, $"+{ApiTokens.ApiTokensAdmin.ServiceDefaultDays} days"));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Deletes the archive's API tokens with <c>admin:high</c>: one revoked after the export would otherwise work again
    /// for what's left of its 24 hours. They're short-lived anyway; the Admin makes a new one with their code.
    /// </summary>
    private static void ClearHighRiskTokens(SqliteConnection connection, List<(string Type, string Name)> objects)
    {
        if (objects.FirstOrDefault(o => o.Type == "table" && string.Equals(o.Name, "ApiTokens", StringComparison.OrdinalIgnoreCase)) is not { Name: { } tokens })
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {Quote(tokens)} WHERE ' ' || Scopes || ' ' LIKE '% admin:high %'";
        command.ExecuteNonQuery();
    }

    /// <summary>What to tell admins after <paramref name="accounts"/> accounts lost their recovery codes in a restore.</summary>
    public static string RecoveryCodesCleared(int accounts) =>
        $"Two-factor recovery codes of {accounts} account(s) were cleared, since codes used after the export would work again; " +
        "two-factor sign-in stays on. Everyone who uses it should make new recovery codes under Account › Security.";

    private static int ClearRecoveryCodes(SqliteConnection connection, List<(string Type, string Name)> objects)
    {
        if (objects.FirstOrDefault(o => o.Type == "table" && string.Equals(o.Name, "Users", StringComparison.OrdinalIgnoreCase)) is not { Name: { } users })
        {
            return 0;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table) WHERE name = 'TotpRecoveryCodes' COLLATE NOCASE";
        command.Parameters.AddWithValue("$table", users);
        if (command.ExecuteScalar() is not string column)
        {
            return 0;
        }

        command.Parameters.Clear();
        command.CommandText = $"UPDATE {Quote(users)} SET {Quote(column)} = NULL WHERE {Quote(column)} IS NOT NULL";
        var cleared = command.ExecuteNonQuery();
        command.CommandText = $"SELECT COUNT(*) FROM {Quote(users)} WHERE {Quote(column)} IS NOT NULL";
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
        {
            throw new InvalidDataException("The archive's database still has two-factor recovery codes after clearing them; refused.");
        }

        return cleared;
    }

    private static List<(string Type, string Name)> SchemaObjects(SqliteConnection connection)
    {
        var objects = new List<(string, string)>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name FROM sqlite_master";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            objects.Add((reader.GetString(0), reader.GetString(1)));
        }

        return objects;
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    // The old database and its WAL/journal move together (a stale WAL beside the new file would corrupt it). If the swap
    // fails they all move back; if any database file is still set aside then (one that couldn't move back now, or one an
    // earlier failed start left there), startup stops, since the database without its WAL could lose what was committed
    // last.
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
        catch (Exception exception)
        {
            if (RollBack(moved, previous) is { Count: > 0 } stuck)
            {
                throw new InvalidOperationException(
                    $"A restore failed and HomePort couldn't put all of its database back: {string.Join(", ", stuck)} still in {previous}. " +
                    "HomePort didn't start, so it doesn't run on a database without them. Fix the cause (the inner error says what failed) and " +
                    $"start HomePort again to retry the restore, or move them back to {Path.GetDirectoryName(live)} and delete its " +
                    $"{BackupFolders.PendingFolderName} folder to give the restore up.",
                    exception);
            }

            throw;
        }
    }

    /// <summary>
    /// Moves each file back where it came from, newest move first, and returns the names of the database files still in
    /// <paramref name="previous"/> afterwards: this restore's own folder, so whatever is left there didn't get back.
    /// </summary>
    internal static List<string> RollBack(List<(string From, string To)> moved, string previous)
    {
        foreach (var (from, to) in Enumerable.Reverse(moved))
        {
            try
            {
                File.Move(to, from, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still in previous, so it's reported below.
            }
        }

        return [.. DatabaseFiles.Select(suffix => DatabaseSetup.DatabaseFileName + suffix).Where(name => File.Exists(Path.Combine(previous, name)))];
    }

    // Throws when it can't finish; the restored folder stays staged until it's in place, so a later start finishes it.
    private static void ReplaceFolder(string dataPath, string files, string previous, string relative)
    {
        var native = relative.Replace('/', Path.DirectorySeparatorChar);
        var current = Path.Combine(dataPath, native);
        var restored = Path.Combine(files, native);
        if (!Directory.Exists(restored))
        {
            // Moved in already, by a start that stopped before it could record it.
            return;
        }

        if (Directory.Exists(current))
        {
            var aside = Path.Combine(previous, native);
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            Directory.Move(current, aside);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        Directory.Move(restored, current);
    }

    // The security alerts watcher's checkpoint belongs to the database that was replaced: its audit cursor can be past
    // the restored log's end (new entries would be skipped until the ids caught up) and its snapshots of admins and
    // settings describe the old data. Without it the watcher takes a fresh baseline from the restored database. Throws
    // when a file can't be moved; moving again after a stop is safe.
    private static void SetAlertStateAside(string dataPath, string previous)
    {
        foreach (var name in AlertStateFiles)
        {
            if (File.Exists(Path.Combine(dataPath, name)))
            {
                File.Move(Path.Combine(dataPath, name), Path.Combine(previous, name), overwrite: true);
            }
        }
    }

    // The restored database is in place but not open yet: re-protect its secrets and the Entra certificate with the live
    // key ring, reading them with the archive's keys (in a throwaway ring) where the live ring can't. The archive's keys
    // never go into keys/. Only a value that can't be read is a warning; anything else throws.
    private static void Reprotect(string dataPath, string files, string previous, IDataProtectionProvider live, List<string> warnings)
    {
        var archiveKeys = Path.Combine(files, "keys");
        var found = new List<string>();
        using var ring = ArchiveKeyRing.Open(archiveKeys, dataPath, found);
        var secrets = ArchiveSecrets.Secrets(Path.Combine(dataPath, DatabaseSetup.DatabaseFileName), ring?.Provider, live, rewrite: true);
        if (secrets.Unreadable.Count > 0)
        {
            found.Add($"These stored secrets couldn't be read and have to be entered again: {ArchiveSecrets.Names(secrets.Unreadable)}.");
        }

        var liveCertificate = Path.Combine(PrivateDirectory.Ensure(Path.Combine(dataPath, "keys")).FullName, EntraCertificate.FileName);
        if (ArchiveSecrets.Certificate(Path.Combine(archiveKeys, EntraCertificate.FileName), liveCertificate, previous, ring?.Provider, live, install: true) == false)
        {
            found.Add("The Entra sign-in certificate in the archive couldn't be read; make a new one on the single sign-on page.");
        }

        // Only once the step finished, so a retry doesn't report them twice.
        warnings.AddRange(found);
    }

    private static InvalidOperationException Stopped(ILogger logger, string folder, string step, Exception exception)
    {
        LogStopped(logger, step, exception);
        return new InvalidOperationException(
            $"A restore stopped part way, while {step}. HomePort didn't start, so it can finish the restore at the next start; " +
            $"the staged files are kept in {folder}. Fix the cause (the inner error says what failed) and start HomePort again.", exception);
    }

    // Notes the safety copy as before-restore (what the retention spares) unless it says so already. Throws when the note
    // can't be written. One deleted by hand in the meantime is left gone.
    private static void MarkSafetyCopy(string dataPath, string name)
    {
        var path = Path.Combine(dataPath, DatabaseSetup.BackupFolderName, name);
        if (!DatabaseBackups.IsBackupName(name) || !File.Exists(path))
        {
            return;
        }

        var note = BackupNote.Read(path);
        if (note.Kind != BackupNote.BeforeRestore)
        {
            (note with { Kind = BackupNote.BeforeRestore }).Save(path);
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

    [LoggerMessage(EventId = 1900, Level = LogLevel.Warning, Message = "Restored from the archive made {Created:u}; the database before it was copied to backups/{Backup}")]
    private static partial void LogApplied(ILogger logger, DateTime created, string backup);

    [LoggerMessage(EventId = 1901, Level = LogLevel.Error, Message = "The staged restore couldn't be applied; HomePort starts with the database it had")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1903, Level = LogLevel.Critical, Message = "The restore stopped while {Step}; HomePort doesn't start until it can finish")]
    private static partial void LogStopped(ILogger logger, string step, Exception exception);

    [LoggerMessage(EventId = 1902, Level = LogLevel.Warning, Message = "Restore: {Warning}")]
    private static partial void LogWarning(ILogger logger, string warning);
}
