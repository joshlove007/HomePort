using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin.Audit;

/// <summary>
/// Deletes audit entries older than <see cref="AuditSettings.RetentionDays"/>, and the list of sent alerts after a month
/// (<see cref="SecurityAlertSender.PruneAsync"/>), daily, once <see cref="CleanUpGuard"/> trusts the clock.
/// </summary>
internal sealed partial class AuditRetention(IServiceScopeFactory scopes, CleanUpGuard guard, TimeProvider time, ILogger<AuditRetention> logger) : BackgroundService
{
    /// <summary>Small batches keep each delete's write lock short, so sign-ins aren't held up behind a big purge.</summary>
    internal const int BatchSize = 1000;

    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(CleanUpGuard.FirstRun, time, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await guard.CountFromAsync(stoppingToken) is { } from)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                    await SecurityAlertSender.PruneAsync(db, time, from, stoppingToken);
                    if (await PruneAsync(db, time, from, stoppingToken) is > 0 and var deleted)
                    {
                        LogPruned(logger, deleted);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogPruneFailed(logger, exception);
            }

            await Task.Delay(Interval, time, stoppingToken);
        }
    }

    /// <summary>Deletes what's past the retention period in batches, each recorded in its own <c>audit.prune</c> entry. Ages count from <paramref name="from"/>.</summary>
    internal static async Task<int> PruneAsync(HomePortDb db, TimeProvider time, DateTime from, CancellationToken cancellationToken)
    {
        var days = (await new SettingsStore(db, time).GetAsync<AuditSettings>(AuditSettings.Section, cancellationToken)).RetentionDays;
        if (days <= 0)
        {
            return 0;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var keep = TimeSpan.FromDays(Math.Min(days, AuditSettings.MaxRetentionDays));
        var cutoff = from - keep;
        var undatedUpTo = await UndatedEntries.UpToAsync(db, time, "audit", db.AuditLog.Where(a => a.Time < UndatedEntries.First).Select(a => a.Id), from, keep, cancellationToken);
        var total = 0;
        int deleted;
        do
        {
            // Each batch commits together with its own audit.prune entry, so a run that stops halfway is recorded exactly.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            deleted = await PruneBatch(db, cutoff, undatedUpTo).ExecuteDeleteAsync(cancellationToken);
            if (deleted > 0)
            {
                db.AuditLog.Add(new AuditEntry { Time = now, Action = "audit.prune", Detail = $"{deleted} entry(ies) older than {days} day(s)" });
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            total += deleted;
        }
        while (deleted == BatchSize);

        return total;
    }

    /// <summary>
    /// The next batch to delete, oldest first. Ordered by Time then Id (the index's own order: SQLite stores the row id
    /// after Time in IX_AuditLog_Time), so the cutoff and limit are a seek on that index, not a scan and a sort.
    /// Undated ones only up to <paramref name="undatedUpTo"/> (<see cref="UndatedEntries"/>).
    /// </summary>
    internal static IQueryable<AuditEntry> PruneBatch(HomePortDb db, DateTime cutoff, long undatedUpTo) =>
        db.AuditLog.Where(a => a.Time < cutoff && (a.Time >= UndatedEntries.First || a.Id <= undatedUpTo)).OrderBy(a => a.Time).ThenBy(a => a.Id).Take(BatchSize);

    /// <summary>Changes the retention period. Admins only: a co-admin could otherwise erase the record of what they did.</summary>
    internal static async Task<AdminError?> SetDaysAsync(HomePortDb db, CurrentUser caller, int days, TimeProvider time, Func<CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only admins can change how long the audit log is kept.");
        }

        if (days is < 0 or > AuditSettings.MaxRetentionDays)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Enter 0 (keep forever) to {AuditSettings.MaxRetentionDays} days.");
        }

        var store = new SettingsStore(db, time);
        var settings = await store.GetAsync<AuditSettings>(AuditSettings.Section, cancellationToken);
        if (settings.RetentionDays == days)
        {
            return null;
        }

        // 0 keeps everything.
        if (days != 0 && (settings.RetentionDays == 0 || days < settings.RetentionDays) && await confirm(CancellationToken.None) is { } unconfirmed)
        {
            return unconfirmed;
        }

        AdminAudit.Add(db, caller, time, "audit.retention", $"{settings.RetentionDays} to {days} day(s)");
        settings.RetentionDays = days;
        await store.SaveAsync(AuditSettings.Section, settings, cancellationToken);
        return null;
    }

    [LoggerMessage(EventId = 900, Level = LogLevel.Information, Message = "Deleted {Count} audit entries past the retention period")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(EventId = 901, Level = LogLevel.Error, Message = "Pruning the audit log or the list of sent alerts failed; it's tried again tomorrow")]
    private static partial void LogPruneFailed(ILogger logger, Exception exception);
}
