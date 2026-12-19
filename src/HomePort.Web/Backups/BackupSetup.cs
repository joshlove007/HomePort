using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace HomePort.Web.Backups;

/// <summary>
/// Backup and restore (docs/backup.md): scheduled backups, encrypted exports, and restores staged on the admin page
/// (<c>Components/Admin/BackupsPage.razor</c>) and applied at the next start.
/// </summary>
internal static class BackupSetup
{
    public static void AddHomePortBackups(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<BackupExports>();
        builder.Services.AddSingleton<RestoreOutcomes>();
        builder.Services.AddHostedService<BackupScheduler>();
    }

    /// <summary>
    /// Applies a restore staged before the last stop. Program.cs calls this right after building the app and before the
    /// migrations, so nothing has opened the database yet.
    /// </summary>
    public static async Task ApplyPendingRestoreAsync(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<HomePortOptions>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PendingRestore));
        var outcome = await PendingRestore.ApplyAsync(options.ResolvedDataPath, app.Services.GetRequiredService<TimeProvider>(), logger,
            app.Services.GetRequiredService<IKeyManager>());
        app.Services.GetRequiredService<RestoreOutcomes>().Last = outcome;
    }
}
