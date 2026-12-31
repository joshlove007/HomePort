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

        // The newest of three. The time in settings: deleting backups (by hand or by the retention) doesn't make the next one
        // due early. The backups on disk and those made since the start: one that couldn't be noted in the database counts too.
        // A time in the future, from a clock that ran ahead, doesn't count: nothing would be backed up until then.
        var unnoted = services.GetRequiredService<UnnotedBackups>().Made;
        var latest = BackupCatalog.List(db).Where(b => b.Note.Kind == BackupNote.Scheduled).Select(b => BackupCatalog.Stamp(b.Name))
            .Append(state.LastRun).Concat(unnoted.Select(made => (DateTime?)made.Time))
            .Where(made => made is { } at && !BackupCatalog.IsAhead(at, now)).Max();
        string? name = null;
        if (latest is not { } last || now - last >= interval - Slack)
        {
            name = (await DatabaseBackups.CreateAsync(DatabaseBackups.DatabasePath(db), time, BackupNote.Scheduled, cancellationToken)).Name;
            unnoted.Add((name, now));
        }

        if (unnoted.Count > 0)
        {
            db.AuditLog.AddRange(unnoted.Select(made => new AuditEntry { Time = made.Time, Action = "database.backup", Detail = $"Backup {made.Name} (scheduled)" }));
            await store.SaveAsync(BackupScheduleState.Section, new BackupScheduleState { LastRun = unnoted[^1].Time }, cancellationToken);
            unnoted.Clear();

            // Only now: a round that failed never costs an older backup.
            await BackupsAdmin.PruneAsync(services, null, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        return name;
    }

    [LoggerMessage(EventId = 1910, Level = LogLevel.Warning, Message = "A scheduled backup (or noting a restore in the audit log) failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

/// <summary>
/// Scheduled backups made since the start that aren't in the audit log and the settings yet, because writing that failed: the
/// next round tries that again instead of making another backup. Only the scheduler's rounds use it, one at a time.
/// </summary>
internal sealed class UnnotedBackups
{
    public List<(string Name, DateTime Time)> Made { get; } = [];
}
