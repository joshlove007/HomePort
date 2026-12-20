using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;

namespace HomePort.Web.Backups;

/// <summary>Downloads for the Backup &amp; restore page; Admins only. Both are audited.</summary>
internal static class BackupEndpoints
{
    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var backups = app.MapGroup("/api/backups").RequireGroup(GroupLevels.Admin);
        backups.MapGet("/files/{name}", DownloadBackupAsync);
        backups.MapGet("/exports/{ticket}", DownloadExportAsync);
    }

    private static async Task<IResult> DownloadBackupAsync(string name, HttpContext http, HomePortDb db, TimeProvider time)
    {
        if (DatabaseBackups.Find(db, name) is not { } path)
        {
            return Results.NotFound();
        }

        AdminAudit.Add(db, CurrentUser.From(http), time, "database.backup.download", $"Backup {name}");
        await db.SaveChangesAsync(http.RequestAborted);
        NoStore(http);
        return Results.File(path, "application/vnd.sqlite3", name);
    }

    private static async Task<IResult> DownloadExportAsync(string ticket, HttpContext http, HomePortDb db, TimeProvider time, BackupExports exports)
    {
        var caller = CurrentUser.From(http);
        if (caller.Id is not { } userId || exports.Take(ticket, userId) is not { } export)
        {
            return Results.NotFound();
        }

        AdminAudit.Add(db, caller, time, "database.export.download", $"Encrypted export {export.FileName}");
        await db.SaveChangesAsync(http.RequestAborted);
        NoStore(http);

        // Deleted once the response is sent: one download per export.
        var stream = new FileStream(export.Path, FileMode.Open, FileAccess.Read, FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        return Results.File(stream, "application/octet-stream", export.FileName);
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";
}
