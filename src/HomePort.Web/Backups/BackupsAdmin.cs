using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Backups;

/// <summary>A finished export, ready for the browser to fetch once at <c>/api/backups/exports/{Ticket}</c>.</summary>
internal sealed record ExportReady(string Ticket, string FileName, long Size, bool IncludesKeyRing);

/// <summary>
/// What the Backup &amp; restore page does (<c>Components/Admin/BackupsPage.razor</c>). Every action checks first that
/// the caller is still a signed-in Admin (not a Co-Admin), and is audited without passphrases or file contents. What takes
/// the data out of HomePort, or replaces it, also asks them to confirm it's them (<see cref="SignInProof"/>), each time.
/// </summary>
internal static class BackupsAdmin
{
    public const int ExportsPerWindow = 6;
    public const int OpensPerWindow = 10;

    private const string FewerRefusal =
        "Making fewer backups or keeping fewer of them is High risk: it needs a token with admin:high, or a person.";

    private static readonly AdminError AdminsOnly =
        new(StatusCodes.Status403Forbidden, "Only Admins can back up and restore. If your session ended, sign in again.");

    private const string Purpose = "backup-code";

    /// <summary>
    /// Held while a restore is staged or cancelled, and while a restart is allowed (<see cref="AppRestart.AskAsync"/>): the
    /// restore somebody said yes to can't become another one before HomePort stops.
    /// </summary>
    internal static readonly SemaphoreSlim Staging = new(1, 1);

    /// <summary>The answer's code when another restore was staged, or the named one cancelled, after the question was asked.</summary>
    public const string StagedChangedCode = "restore.staged-changed";

    internal static readonly AdminError StagedChanged =
        new(StatusCodes.Status409Conflict, "The staged restore changed while you were asked. Look at it and decide again.", Code: StagedChangedCode);

    private static readonly AdminError Ended =
        new(StatusCodes.Status409Conflict, "HomePort deleted its copy, because the page closed or nothing happened for an hour. Start again.");

    /// <summary>The caller as they are now, when they're a signed-in Admin; else null.</summary>
    public static async Task<CurrentUser?> AdminAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        if (caller.IsScopedToken)
        {
            return null;
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), caller, now, cancellationToken) is { GroupId: GroupLevels.Admin } admin
            ? admin
            : null;
    }

    public static async Task<(BackupFile? Backup, AdminError? Error)> CreateBackupAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit(
            $"backup:{admin.Id!.Value.ToString(CultureInfo.InvariantCulture)}", MaintenanceCompatEndpoints.BackupsPerWindow, MaintenanceCompatEndpoints.BackupWindow))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of backups. Try again in a few minutes."));
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        BackupFile backup;
        try
        {
            backup = await DatabaseBackups.CreateAsync(DatabaseBackups.DatabasePath(db), time, BackupNote.Manual, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The backup failed; nothing was kept. Try again."));
        }

        await KeepAsync(services, admin, backup, cancellationToken);
        return (backup, null);
    }

    /// <summary>
    /// After a backup made by hand (this page or <c>POST /api/v2/backup</c>): audits it and, once that's saved, applies the retention.
    /// </summary>
    internal static async Task KeepAsync(IServiceProvider services, CurrentUser caller, BackupFile backup, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "database.backup", $"Backup {backup.Name}");
        await db.SaveChangesAsync(cancellationToken);
        await PruneAsync(services, caller, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Applies the retention after a new backup, audited in the caller's next save.</summary>
    internal static async Task PruneAsync(IServiceProvider services, CurrentUser? caller, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = await BackupSettings.ReadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var deleted = BackupCatalog.Prune(db, settings.KeepLast, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
        if (deleted.Count > 0)
        {
            var detail = $"Kept the newest {settings.KeepLast}; deleted {string.Join(", ", deleted)}";
            var time = services.GetRequiredService<TimeProvider>();
            if (caller is null)
            {
                db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, Action = "database.backup.prune", Detail = Cap(detail) });
            }
            else
            {
                AdminAudit.Add(db, caller, time, "database.backup.prune", detail);
            }
        }
    }

    /// <summary>A ticket to download backup <paramref name="name"/> with, once (<see cref="BackupExports"/>).</summary>
    public static async Task<(string? Ticket, AdminError? Error)> DownloadBackupAsync(
        IServiceProvider services, CurrentUser caller, string name, string? code, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        if (DatabaseBackups.Find(services.GetRequiredService<HomePortDb>(), name) is not { } path)
        {
            return (null, new AdminError(StatusCodes.Status404NotFound, "That backup is gone already."));
        }

        return await SignInProof.RequireAsync(AdminCall.ForPage(services, admin), ConfirmGroup.Backups, code, Purpose, cancellationToken) is { } refused
            ? (null, refused)
            : (services.GetRequiredService<BackupExports>().Add(path, admin.Id!.Value, name, keep: true), null);
    }

    public static async Task<AdminError?> DeleteBackupAsync(IServiceProvider services, CurrentUser caller, string name, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return AdminsOnly;
        }

        var db = services.GetRequiredService<HomePortDb>();
        bool deleted;
        try
        {
            deleted = DatabaseBackups.Delete(db, name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AdminError(StatusCodes.Status500InternalServerError, "That backup couldn't be deleted. Check that HomePort can write to its backups folder.");
        }

        if (!deleted)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That backup is gone already.");
        }

        AdminAudit.Add(db, admin, services.GetRequiredService<TimeProvider>(), "database.backup.delete", $"Backup {name}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public static async Task<AdminError?> SaveSettingsAsync(IServiceProvider services, CurrentUser caller, BackupSettings settings, CancellationToken cancellationToken)
    {
        return await AdminAsync(services, caller, cancellationToken) is { } admin
            ? await SaveSettingsAsync(AdminCall.ForPage(services, admin), settings, cancellationToken)
            : AdminsOnly;
    }

    /// <summary>The save itself, for the page and <c>PATCH /settings/backups</c>. A caller of the API has been checked by then.</summary>
    public static async Task<AdminError?> SaveSettingsAsync(AdminCall call, BackupSettings settings, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return AdminsOnly;
        }

        if (settings.Problem() is { } problem)
        {
            return ApiBody.FieldError(problem.Field, problem.Message);
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var stored = await BackupSettings.ReadAsync(store, cancellationToken);
        if (settings.KeepsLessThan(stored) && call.HighRisk("Making fewer backups or keeping fewer of them", FewerRefusal) is { } high)
        {
            return high;
        }

        settings.Other = stored.Other;
        var changed = new List<string>();
        if (settings.Schedule != stored.Schedule)
        {
            changed.Add($"schedule {settings.Schedule}");
        }

        if (settings.KeepLast != stored.KeepLast)
        {
            changed.Add($"keep {(settings.KeepLast == 0 ? "all" : settings.KeepLast.ToString(CultureInfo.InvariantCulture))}");
        }

        AdminAudit.Add(call, "database.backup.settings", $"Backups: {ChangedFields.Words(changed)}");
        await store.SaveAsync(BackupSettings.Section, settings, cancellationToken);
        return null;
    }

    public static async Task<(ExportReady? Export, AdminError? Error)> ExportAsync(
        IServiceProvider services, CurrentUser caller, string? passphrase, string? confirmation, bool includeKeyRing, string? code, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        if (BackupExport.CheckPassphrase(passphrase, confirmation) is { } problem)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, problem));
        }

        if (await SignInProof.RequireAsync(AdminCall.ForPage(services, admin), ConfirmGroup.Backups, code, Purpose, cancellationToken) is { } refused)
        {
            return (null, refused);
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit($"backup-export:{admin.Id!.Value.ToString(CultureInfo.InvariantCulture)}", ExportsPerWindow, MaintenanceCompatEndpoints.BackupWindow))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of exports. Try again in a few minutes."));
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var dataPath = services.GetRequiredService<HomePortOptions>().ResolvedDataPath;
        string path;
        BackupManifest manifest;
        try
        {
            // Key derivation and compression take a moment; keep them off the page's thread.
            (path, manifest) = await Task.Run(() => BackupExport.CreateAsync(DatabaseBackups.DatabasePath(db), dataPath, passphrase!, includeKeyRing, time, cancellationToken), cancellationToken);
        }
        catch (BackupArchiveException exception)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The export failed; nothing was kept. Try again."));
        }

        var fileName = BackupExport.FileName(manifest.Created);
        var ticket = services.GetRequiredService<BackupExports>().Add(path, admin.Id!.Value, fileName);
        AdminAudit.Add(db, admin, time, "database.export",
            $"Encrypted export {fileName}, {(manifest.IncludesKeyRing ? "with the key ring" : "without the key ring")}, {manifest.Files.Count} files");
        await db.SaveChangesAsync(cancellationToken);
        return (new ExportReady(ticket, fileName, new FileInfo(path).Length, manifest.IncludesKeyRing), null);
    }

    /// <summary>Opens an uploaded archive with its passphrase and previews it (step 1 of a restore).</summary>
    public static async Task<(RestorePreview? Preview, AdminError? Error)> OpenAsync(
        IServiceProvider services, CurrentUser caller, RestoreUpload upload, string? passphrase, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        using var step = upload.Use();
        if (step is null)
        {
            return (null, Ended);
        }

        if (!upload.HasArchive)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Upload an archive first."));
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Type the archive's passphrase."));
        }

        if (!MayOpen(services, admin))
        {
            return (null, TooManyOpens);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var known = db.Database.GetMigrations().ToList();
        RestorePreview preview;
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            preview = await Task.Run(() => RestoreChecks.OpenAsync(upload, passphrase, known, now, cancellationToken), cancellationToken);
        }
        catch (BackupArchiveException exception)
        {
            AdminAudit.Add(db, admin, time, "database.restore.rejected", exception.Message);
            await db.SaveChangesAsync(cancellationToken);
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The archive couldn't be unpacked here. Check the free space in the data folder."));
        }

        AdminAudit.Add(db, admin, time, preview.CanRestore ? "database.restore.preview" : "database.restore.rejected",
            $"Archive made {Stamp(preview.Created)} by HomePort {preview.HomePortVersion}, schema {preview.Migration ?? "none"} ({preview.Age.ToString().ToLowerInvariant()})");
        await db.SaveChangesAsync(cancellationToken);
        return (preview, null);
    }

    /// <summary>
    /// Steps 1 and 2 for a backup in the list: copies it, reads what it holds and rehearses restoring it. Step 3 is
    /// <see cref="StageAsync"/>, as for an uploaded archive.
    /// </summary>
    public static async Task<(RehearsalReport? Report, AdminError? Error)> PrepareBackupAsync(
        IServiceProvider services, CurrentUser caller, RestoreUpload upload, string name, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        using var step = upload.Use();
        if (step is null)
        {
            return (null, Ended);
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (DatabaseBackups.Find(db, name) is not { } path)
        {
            return (null, new AdminError(StatusCodes.Status404NotFound, "That backup isn't there any more."));
        }

        if (!MayOpen(services, admin))
        {
            return (null, TooManyOpens);
        }

        var time = services.GetRequiredService<TimeProvider>();
        var known = db.Database.GetMigrations().ToList();
        RestorePreview preview;
        try
        {
            preview = await Task.Run(() => RestoreChecks.OpenBackup(upload, path, known), cancellationToken);
        }
        catch (BackupArchiveException exception)
        {
            AdminAudit.Add(db, admin, time, "database.restore.rejected", $"Backup {name}: {exception.Message}");
            await db.SaveChangesAsync(cancellationToken);
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The backup couldn't be copied to check it. Check the free space in the data folder."));
        }

        if (!preview.CanRestore)
        {
            AdminAudit.Add(db, admin, time, "database.restore.rejected", $"Backup {name}, schema {preview.Migration ?? "none"} ({preview.Age.ToString().ToLowerInvariant()})");
            await db.SaveChangesAsync(cancellationToken);
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, preview.Age == SchemaAge.Newer
                ? $"This backup is from a newer HomePort{(preview.HomePortVersion.Length > 0 ? $" ({preview.HomePortVersion})" : null)}, so it can't be restored here. Update HomePort first."
                : "There's no HomePort database in this backup, so it can't be restored."));
        }

        return await RehearseAsync(services, admin, upload, cancellationToken);
    }

    /// <summary>What restoring <paramref name="upload"/> would change, for the question before it's staged. Only after a rehearsal that passed.</summary>
    public static async Task<IReadOnlyList<RestoreEffect>> EffectsAsync(IServiceProvider services, RestoreUpload upload, CancellationToken cancellationToken) =>
        upload is { Preview: { } preview, Rehearsal: { Passed: true } report }
            ? await RestoreEffects.ListAsync(services.GetRequiredService<HomePortDb>(), preview, report, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken)
            : [];

    private static readonly AdminError TooManyOpens = new(StatusCodes.Status429TooManyRequests, "Too many tries. Wait a few minutes before trying again.");

    private static bool MayOpen(IServiceProvider services, CurrentUser admin) =>
        services.GetRequiredService<RequestLimits>().TryHit($"restore-open:{admin.Id!.Value.ToString(CultureInfo.InvariantCulture)}", OpensPerWindow, MaintenanceCompatEndpoints.BackupWindow);

    /// <summary>Step 2: restores into a throwaway folder, migrates and checks it there.</summary>
    public static async Task<(RehearsalReport? Report, AdminError? Error)> RehearseAsync(
        IServiceProvider services, CurrentUser caller, RestoreUpload upload, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        using var step = upload.Use();
        if (step is null)
        {
            return (null, Ended);
        }

        if (upload.Preview is not { CanRestore: true })
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "Open an archive that can be restored first."));
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var dataPath = services.GetRequiredService<HomePortOptions>().ResolvedDataPath;
        var keys = services.GetRequiredService<IDataProtectionProvider>();
        RehearsalReport report;
        try
        {
            report = await Task.Run(() => RestoreChecks.RehearseAsync(upload, dataPath, keys, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The rehearsal couldn't run here. Check the free space in the data folder."));
        }

        AdminAudit.Add(db, admin, time, report.Passed ? "database.restore.rehearsal" : "database.restore.rehearsal.failed",
            report.Passed
                ? $"Passed: {report.MigrationsApplied} migration(s) applied, {report.SecretsReadable} of {report.SecretsTotal} secrets readable"
                : $"{report.Problems.Count} problem(s): {string.Join(" ", report.Problems)}");
        await db.SaveChangesAsync(cancellationToken);
        return (report, null);
    }

    /// <summary>
    /// Step 3: stages the checked files for the next start. <paramref name="replaces"/> is the staged restore the caller was
    /// told this one replaces (<see cref="PendingRestore.KeyOf"/>), null for none; <see cref="StagedChanged"/> when it's another by now.
    /// </summary>
    public static async Task<(PendingRestoreMarker? Marker, AdminError? Error)> StageAsync(
        IServiceProvider services, CurrentUser caller, RestoreUpload upload, string? code, CancellationToken cancellationToken, string? replaces = null)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly);
        }

        using var step = upload.Use();
        if (step is null)
        {
            return (null, Ended);
        }

        if (upload.Preview is not { CanRestore: true } || upload.Rehearsal is not { Passed: true })
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "Run a rehearsal that passes first."));
        }

        // Again, on the very files that are staged: a section HomePort can't read would stop it at startup.
        List<string> unreadable;
        try
        {
            unreadable = SettingsCheck.Problems(RestoreChecks.DatabaseIn(upload));
        }
        catch (SqliteException)
        {
            unreadable = ["The archive's settings can't be read."];
        }

        if (unreadable.Count > 0)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, string.Join(" ", unreadable)));
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var dataPath = services.GetRequiredService<HomePortOptions>().ResolvedDataPath;
        // Before their code is used up, and again below, where nobody else can stage.
        if (PendingRestore.KeyOf(PendingRestore.Waiting(dataPath)) != replaces)
        {
            return (null, StagedChanged);
        }

        if (await SignInProof.RequireAsync(AdminCall.ForPage(services, admin), ConfirmGroup.Backups, code, Purpose, cancellationToken) is { } refused)
        {
            return (null, refused);
        }

        PendingRestoreMarker marker;
        await Staging.WaitAsync(cancellationToken);
        try
        {
            if (services.GetRequiredService<AppRestart>().Asked)
            {
                return (null, new AdminError(StatusCodes.Status409Conflict, "HomePort is restarting. Restore this once it's back."));
            }

            if (PendingRestore.KeyOf(PendingRestore.Waiting(dataPath)) != replaces)
            {
                return (null, StagedChanged);
            }

            marker = PendingRestore.Stage(upload, dataPath, admin.Id, admin.Username, time);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, new AdminError(StatusCodes.Status500InternalServerError, "The restore couldn't be staged. Check the free space in the data folder."));
        }
        finally
        {
            Staging.Release();
        }

        AdminAudit.Add(db, admin, time, "database.restore.staged",
            marker.Backup is { } backup
                ? $"Backup {backup}, made {Stamp(marker.ArchiveCreated)}; applies at the next start"
                : $"Archive made {Stamp(marker.ArchiveCreated)}, {(marker.IncludesKeyRing ? "with" : "without")} the key ring; applies at the next start");
        await db.SaveChangesAsync(cancellationToken);
        return (marker, null);
    }

    public static async Task<AdminError?> CancelStagedAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return AdminsOnly;
        }

        bool cancelled;
        await Staging.WaitAsync(cancellationToken);
        try
        {
            cancelled = PendingRestore.Cancel(services.GetRequiredService<HomePortOptions>().ResolvedDataPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new AdminError(StatusCodes.Status500InternalServerError, "The staged restore couldn't be removed. Try again.");
        }
        finally
        {
            Staging.Release();
        }

        if (!cancelled)
        {
            return new AdminError(StatusCodes.Status404NotFound, "No restore is staged.");
        }

        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, admin, services.GetRequiredService<TimeProvider>(), "database.restore.cancel", "Staged restore removed");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Writes this start's restore outcome to the (now restored) audit log after the swap, once: the entry starts with
    /// the restore's id from its marker, and a start after a crash between the entry and the clean-up finds it.
    /// </summary>
    internal static async Task AuditOutcomeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var outcomes = services.GetRequiredService<RestoreOutcomes>();
        if (outcomes.Last is not { } outcome || outcome.Marker is not { } marker)
        {
            return;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var prefix = $"Restore {marker.RestoreId ?? "unknown"}: ";
        if (marker.RestoreId is not null &&
            await db.AuditLog.AnyAsync(entry => entry.Action.StartsWith("database.restore") && entry.Detail != null && entry.Detail.StartsWith(prefix), cancellationToken))
        {
            return;
        }

        var source = marker.Backup is { } backup ? $"backup {backup}" : "archive";
        var detail = prefix + (outcome.Applied
            ? $"{source} made {Stamp(marker.ArchiveCreated)}, staged by {marker.StagedBy ?? "an admin"}; the database before it is {outcome.SafetyBackup ?? "not kept (there was none)"}"
            : $"{source} made {Stamp(marker.ArchiveCreated)}, staged by {marker.StagedBy ?? "an admin"}: {outcome.Problem}");
        if (outcome.Warnings.Count > 0)
        {
            detail += " " + string.Join(" ", outcome.Warnings);
        }

        db.AuditLog.Add(new AuditEntry
        {
            Time = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
            Action = outcome.Applied ? "database.restore" : "database.restore.failed",
            Detail = Cap(detail),
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Stamp(DateTime time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Cap(string detail) => detail.Length > 2000 ? detail[..2000] : detail;
}
