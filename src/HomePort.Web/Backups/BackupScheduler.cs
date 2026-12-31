using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;

namespace HomePort.Web.Backups;

/// <summary>
/// Scheduled backups (settings section <c>backups</c>): every <see cref="Tick"/> it checks whether the newest scheduled
/// backup is a day (or a week) old and makes one, then applies the retention. It also clears expired exports,
/// abandoned uploads and scratch folders a crash left (<see cref="BackupFolders.DeleteAbandoned"/>), and on start
/// writes the audit entry for a restore applied at this start (after the security alerts watcher took its fresh
/// baseline from the restored database).
/// </summary>
internal sealed partial class BackupScheduler(IServiceScopeFactory scopes, TimeProvider time, ILogger<BackupScheduler> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(15);

    // Sooner after a start: HomePort may have been off for longer than the schedule.
    private static readonly TimeSpan FirstLook = TimeSpan.FromMinutes(1);

    // A daily backup counts as due a little early, so it doesn't creep later by up to a tick every day.
    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(20);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetRequiredService<RestoreOutcomes>().Last is { Applied: true })
            {
                // The restore set the watcher's old checkpoint aside: its first look now takes the baseline at the end
                // of the restored log, so the restore's own entry below is the first thing it reads afterwards. A look
                // that fails (a setting it can't read) is logged; the watcher tries again on its own and startup goes on.
                try
                {
                    await scope.ServiceProvider.GetRequiredService<SecurityAlertWatcher>().ScanAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    LogFailed(logger, exception);
                }
            }

            await BackupsAdmin.AuditOutcomeAsync(scope.ServiceProvider, cancellationToken);
            if (scope.ServiceProvider.GetRequiredService<RestoreOutcomes>().Last is { Applied: true })
            {
                PendingRestore.Complete(scope.ServiceProvider.GetRequiredService<HomePortOptions>().ResolvedDataPath, logger);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not a reason for HomePort not to start.
            LogFailed(logger, exception);
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var wait = FirstLook; !stoppingToken.IsCancellationRequested; wait = Tick)
        {
            try
            {
                await Task.Delay(wait, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await RunDueAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Whatever it is: the next tick tries again, and an exception out of here would stop HomePort.
                LogFailed(logger, exception);
            }
        }
    }

    /// <summary>One round: housekeeping, then a scheduled backup if one is due. Returns the new backup's name, if any.</summary>
    internal static async Task<string?> RunDueAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var time = services.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow().UtcDateTime;
        services.GetRequiredService<BackupExports>().DeleteExpired();
        var dataPath = services.GetRequiredService<HomePortOptions>().ResolvedDataPath;
        RestoreUpload.DeleteAbandoned(dataPath, now);
        BackupFolders.DeleteAbandoned(dataPath);

        var settings = await BackupSettings.ReadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        if (settings.Interval is not { } interval)
        {
            return null;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var state = await BackupScheduleState.ReadAsync(store, cancellationToken);

        // Kept in settings, so deleting backups (by hand or by the retention) doesn't make the next one due early. Before
        // the first recorded run, the newest scheduled backup on disk stands in.
        // A time in the future, from a clock that ran ahead, doesn't count: nothing would be backed up until then.
        var latest = state.LastRun is { } run && !BackupCatalog.IsAhead(run, now) ? run
            : BackupCatalog.List(db).Where(b => b.Note.Kind == BackupNote.Scheduled && !BackupCatalog.IsAhead(b.Created, now)).Select(b => BackupCatalog.Stamp(b.Name)).Max();
        if (latest is { } last && now - last < interval - Slack)
        {
            return null;
        }

        var backup = await DatabaseBackups.CreateAsync(DatabaseBackups.DatabasePath(db), time, BackupNote.Scheduled, cancellationToken);
        db.AuditLog.Add(new AuditEntry { Time = now, Action = "database.backup", Detail = $"Backup {backup.Name} (scheduled)" });
        await BackupsAdmin.PruneAsync(services, null, cancellationToken);
        await store.SaveAsync(BackupScheduleState.Section, new BackupScheduleState { LastRun = now }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return backup.Name;
    }

    [LoggerMessage(EventId = 1910, Level = LogLevel.Warning, Message = "A scheduled backup (or noting a restore in the audit log) failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
