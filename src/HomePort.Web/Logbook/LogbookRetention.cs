using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>
/// Deletes Logbook entries older than <see cref="LogbookSettings.RetentionDays"/> (docs/logbook-events.md §9),
/// daily, once <see cref="CleanUpGuard"/> trusts the clock.
/// </summary>
internal sealed partial class LogbookRetention(IServiceScopeFactory scopes, CleanUpGuard guard, TimeProvider time, ILogger<LogbookRetention> logger) : BackgroundService
{
    private const int BatchSize = 1000;

    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(CleanUpGuard.FirstRun, time, stoppingToken);
            while (true)
            {
                try
                {
                    if (await guard.CountFromAsync(stoppingToken) is { } from)
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await PruneAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), time, from, stoppingToken);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogPruneFailed(logger, exception.GetType().Name);
                }

                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Deletes what both happened and arrived before the retention period, in batches, each recorded in the audit log. Ages count from <paramref name="from"/>.
    /// Records are kept far past the 8 days a late retry can still come in (§7.2).
    /// </summary>
    internal static async Task<int> PruneAsync(HomePortDb db, TimeProvider time, DateTime from, CancellationToken cancellationToken)
    {
        var settings = await new SettingsStore(db, time).GetAsync<LogbookSettings>(LogbookSettings.Section, cancellationToken);
        var days = Math.Clamp(settings.RetentionDays, LogbookSettings.MinRetentionDays, LogbookSettings.MaxRetentionDays);
        var now = time.GetUtcNow().UtcDateTime;
        var keep = TimeSpan.FromDays(days);
        var cutoff = from - keep;
        var undatedUpTo = await UndatedEntries.UpToAsync(db, time, "logbook",
            db.LogbookEntries.Where(e => e.Received < UndatedEntries.First && e.Time < UndatedEntries.First).Select(e => e.Id), from, keep, cancellationToken);
        // By Received, so its index bounds the search. Those received without a clock apart, so the batches don't read past all that stay.
        var old = db.LogbookEntries.Where(e => e.Received >= UndatedEntries.First && e.Received < cutoff && e.Time < cutoff);
        var receivedWithoutClock = db.LogbookEntries.Where(e => e.Received < UndatedEntries.First && e.Time < cutoff && (e.Time >= UndatedEntries.First || e.Id <= undatedUpTo));
        var total = await DeleteAsync(old);
        // Looked for first, outside a write.
        return await receivedWithoutClock.AnyAsync(cancellationToken) ? total + await DeleteAsync(receivedWithoutClock) : total;

        async Task<int> DeleteAsync(IQueryable<LogbookEntry> entries)
        {
            var (all, deleted) = (0, 0);
            do
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                deleted = await entries.OrderBy(e => e.Received).ThenBy(e => e.Id).Take(BatchSize).ExecuteDeleteAsync(cancellationToken);
                if (deleted > 0)
                {
                    db.AuditLog.Add(new AuditEntry { Time = now, Action = "logbook.prune", Detail = $"{deleted} entry(ies) older than {days} day(s)" });
                    await db.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                all += deleted;
            }
            while (deleted == BatchSize);

            return all;
        }
    }

    [LoggerMessage(EventId = 791, Level = LogLevel.Warning, Message = "Old Logbook entries couldn't be deleted ({Error}); it's tried again tomorrow")]
    private static partial void LogPruneFailed(ILogger logger, string error);
}
