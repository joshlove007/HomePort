using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins;
using HomePort.Web.Users.Identity;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Re-reads everyone's directory photo on <see cref="AvatarSettings.CronSchedule"/> while
/// <see cref="AvatarSettings.CronEnabled"/> is on. The settings are read again at least every few minutes and right
/// before a run, so changes apply without a restart. Times are in the server's time zone (<c>TZ</c> in the container).
/// Whatever the settings, it also deletes avatar files nothing refers to any more, once an hour
/// (<see cref="AvatarFiles.SweepOrphansAsync"/>).
/// </summary>
internal sealed partial class AvatarRefreshService(
    IServiceScopeFactory scopes, AvatarSync sync, DirectoryAttributeRefresh attributes, AvatarFiles files, SchedulerHeartbeat heartbeat, TimeProvider time,
    ILogger<AvatarRefreshService> logger) : BackgroundService
{
    /// <summary>How often the settings are re-read while nothing is due.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    /// <summary>How often unreferenced avatar files are swept, and how old they must be (so a picture being saved is never taken).</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var plan = new AvatarRefreshPlan();
        var lastSweep = DateTimeOffset.MinValue;
        var idsChecked = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                heartbeat.Beat(SchedulerHeartbeat.Avatars, time.GetUtcNow());
                if (!idsChecked)
                {
                    await attributes.BackfillMissingAsync(stoppingToken);
                    idsChecked = true;
                }
                if (ClockAhead.HasPassed(SweepInterval, lastSweep, time.GetUtcNow()))
                {
                    lastSweep = time.GetUtcNow();
                    await SweepAsync(stoppingToken);
                }

                if (plan.Poll(await ReadSettingsAsync(stoppingToken), time.GetUtcNow(), time.LocalTimeZone) is { } wait)
                {
                    await Task.Delay(wait, time, stoppingToken);
                    continue;
                }

                try
                {
                    await heartbeat.WhileAsync(SchedulerHeartbeat.Avatars, time, () => RunDirectoryRefreshAsync(sync, attributes, stoppingToken));
                }
                finally
                {
                    plan.Completed(time.GetUtcNow(), time.LocalTimeZone);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A failed run must not stop the host; try again at the next check.
                LogRunFailed(logger, exception);
                await Task.Delay(CheckInterval, time, stoppingToken);
            }
        }
    }

    /// <summary>
    /// One scheduled directory refresh: photos, then the identity attributes of linked accounts. When the photo pass
    /// stopped on a failed lookup bind (or changed settings), the attribute pass doesn't try the same credentials again:
    /// one failed bind per run, so a stale lookup password can't lock the account out.
    /// </summary>
    internal static async Task RunDirectoryRefreshAsync(AvatarSync sync, DirectoryAttributeRefresh attributes, CancellationToken cancellationToken)
    {
        if (!(await sync.RefreshPhotosAsync(cancellationToken)).Stopped)
        {
            await attributes.RefreshAsync(cancellationToken);
        }
    }

    /// <summary>When the refresh runs next after <paramref name="after"/>, or null when it's off or the schedule is invalid.</summary>
    internal static DateTimeOffset? NextRun(AvatarSettings settings, DateTimeOffset after, TimeZoneInfo zone) =>
        settings.Sync && settings.CronEnabled && CronExpression.TryParse(settings.CronSchedule, out var cron) ? cron.Next(after, zone) : null;

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (await files.SweepOrphansAsync(db, (time.GetUtcNow() - SweepInterval).UtcDateTime, cancellationToken) is > 0 and var deleted)
        {
            LogSwept(logger, deleted);
        }
    }

    private async Task<AvatarSettings> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
    }

    [LoggerMessage(EventId = 721, Level = LogLevel.Information, Message = "Deleted {Count} avatar files nothing refers to any more")]
    private static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(EventId = 720, Level = LogLevel.Error, Message = "Scheduled directory photo refresh or avatar file sweep failed")]
    private static partial void LogRunFailed(ILogger logger, Exception exception);
}
