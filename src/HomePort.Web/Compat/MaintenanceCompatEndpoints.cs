using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Plugins;
using HomePort.Web.SelfService;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's backup, database and log routes (docs/spec/api/index.md, "backup", "database", "log"). The spec says level
/// 1; backups and the journal mode are Admin only here, since a backup is the whole database (password hashes, user
/// data, encrypted secrets) and the journal mode changes how every connection writes. Backups are
/// <see cref="DatabaseBackups"/> (SQLite files, not Organizr's zips). HomePort keeps no log files (it logs to the
/// console), so the log routes have nothing to read or purge.
/// </summary>
internal static class MaintenanceCompatEndpoints
{
    public const int BackupsPerWindow = 6;
    public static readonly TimeSpan BackupWindow = TimeSpan.FromMinutes(10);

    public static void MapMaintenanceCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/backup", ListBackups).RequireCompatGroup(GroupLevels.Admin);
        api.MapPost("/backup", CreateBackupAsync).RequireCompatGroup(GroupLevels.Admin).RequireCompatFormKey();
        api.MapGet("/backup/{filename}", DownloadBackup).RequireCompatGroup(GroupLevels.Admin);
        api.MapDelete("/backup/{filename}", DeleteBackupAsync).RequireCompatGroup(GroupLevels.Admin).RequireSameOrigin();

        api.MapGet("/database/journal", ReadJournalAsync).RequireCompatGroup(GroupLevels.Admin);
        api.MapPut("/database/journal/{option}", SetJournalAsync).RequireCompatGroup(GroupLevels.Admin).RequireSameOrigin();

        api.MapGet("/log/{number?}/{trace_id?}", () => OrganizrResponse.Success(Array.Empty<object>(), NoLogFiles))
            .RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapDelete("/log/{number?}", () => OrganizrResponse.Success(null, NoLogFiles))
            .RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
    }

    private const string NoLogFiles = "HomePort keeps no log files: it logs to the console (docker logs). Changes are in the audit log.";

    private static IResult ListBackups(HomePortDb db) =>
        OrganizrResponse.Success(DatabaseBackups.List(db).Select(Row).ToList());

    private static async Task<IResult> CreateBackupAsync(HttpContext http, HomePortDb db, TimeProvider time, RequestLimits limits)
    {
        var caller = CompatCaller.From(http);
        if (!limits.TryHit($"backup:{caller.Id?.ToString(CultureInfo.InvariantCulture) ?? "api"}", BackupsPerWindow, BackupWindow))
        {
            return OrganizrResponse.Error("That's a lot of backups. Try again in a few minutes.", StatusCodes.Status429TooManyRequests);
        }

        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        BackupFile backup;
        try
        {
            backup = await DatabaseBackups.CreateAsync(db, time, http.RequestAborted);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return OrganizrResponse.Error("The backup failed; nothing was kept. Try again.", StatusCodes.Status500InternalServerError);
        }

        // Audited and pruned like a backup from the admin page, so the "keep the newest N" setting holds here too.
        await Backups.BackupsAdmin.KeepAsync(http.RequestServices, caller, backup, http.RequestAborted);
        return OrganizrResponse.Success(Row(backup), "Backup created");
    }

    // On purpose, unlike Organizr: a copy of the database holds everyone's password hashes, so only a person who confirmed
    // it's them gets one, on the page.
    private static IResult DownloadBackup() =>
        OrganizrResponse.Error("Backups can't be downloaded here. An Admin downloads them on HomePort's Backup & restore page.", StatusCodes.Status403Forbidden);

    private static async Task<IResult> DeleteBackupAsync(string filename, HttpContext http, HomePortDb db, TimeProvider time)
    {
        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        if (!DatabaseBackups.Delete(db, filename))
        {
            return OrganizrResponse.Error("Backup not found", StatusCodes.Status404NotFound);
        }

        AdminAudit.Add(db, CompatCaller.From(http), time, "database.backup.delete", $"Backup {filename}");
        await db.SaveChangesAsync(http.RequestAborted);
        return OrganizrResponse.Success(null, "Backup deleted", StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> SetJournalAsync(string option, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var mode = option.Trim().ToUpperInvariant();
        if (!DatabaseJournal.Modes.Contains(mode, StringComparer.Ordinal))
        {
            return OrganizrResponse.Error("option is invalid, use WAL or DELETE", StatusCodes.Status422UnprocessableEntity);
        }

        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        string before, now;
        try
        {
            before = await DatabaseJournal.ReadAsync(db, http.RequestAborted);
            now = await DatabaseJournal.SetAsync(http.RequestServices, db, mode, http.RequestAborted);
        }
        catch (SqliteException exception) when (DatabaseJournal.IsBusy(exception))
        {
            return InUse(null);
        }

        if (now != mode)
        {
            return InUse(now);
        }

        if (before != now)
        {
            AdminAudit.Add(db, CompatCaller.From(http), time, "database.journal", $"Journal mode {before} to {now}");
            await db.SaveChangesAsync(http.RequestAborted);
        }

        return OrganizrResponse.Success(now, $"Journal mode is {now}");
    }

    private static async Task<IResult> ReadJournalAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        try
        {
            return OrganizrResponse.Success(await DatabaseJournal.ReadAsync(db, cancellationToken));
        }
        catch (SqliteException exception) when (DatabaseJournal.IsBusy(exception))
        {
            return InUse(null);
        }
    }

    /// <summary>Another connection holds the database, so SQLite kept (or couldn't even report) the mode.</summary>
    private static IResult InUse(string? mode) => OrganizrResponse.Error(
        mode is null ? "The database is in use. Try again." : $"The database is in use, so the journal mode stays {mode}. Try again.",
        StatusCodes.Status409Conflict, mode);

    private static Dictionary<string, object> Row(BackupFile file) => new()
    {
        ["name"] = file.Name,
        ["size"] = file.Size,
        ["date"] = PluginCompat.Date(file.Created)!,
    };
}
