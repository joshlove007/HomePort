using HomePort.Data;

namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Re-reads everyone's directory photo on <see cref="AvatarSettings.CronSchedule"/> while
/// <see cref="AvatarSettings.CronEnabled"/> is on. The settings are read again every few minutes, so changes apply
/// without a restart. Times are in the server's time zone (<c>TZ</c> in the container).
/// </summary>
internal sealed partial class AvatarRefreshService(IServiceScopeFactory scopes, AvatarSync sync, TimeProvider time, ILogger<AvatarRefreshService> logger) : BackgroundService
{
    /// <summary>How often the settings are re-read while nothing is due.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = time.GetUtcNow();
                var due = NextRun(await ReadSettingsAsync(stoppingToken), lastRun is { } last && last > now ? last : now, time.LocalTimeZone);
                if (due is null || due.Value - now > CheckInterval)
                {
                    await Task.Delay(CheckInterval, time, stoppingToken);
                    continue;
                }

                await Task.Delay(Max(due.Value - now, TimeSpan.Zero), time, stoppingToken);
                lastRun = due;
                // Turned off or changed while waiting: start over.
                if (NextRun(await ReadSettingsAsync(stoppingToken), now, time.LocalTimeZone) != due)
                {
                    continue;
                }

                await sync.RefreshDirectoryPhotosAsync(stoppingToken);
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

    /// <summary>When the refresh runs next after <paramref name="after"/>, or null when it's off or the schedule is invalid.</summary>
    internal static DateTimeOffset? NextRun(AvatarSettings settings, DateTimeOffset after, TimeZoneInfo zone) =>
        settings.Sync && settings.CronEnabled && CronExpression.TryParse(settings.CronSchedule, out var cron) ? cron.Next(after, zone) : null;

    private async Task<AvatarSettings> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    [LoggerMessage(EventId = 720, Level = LogLevel.Error, Message = "Scheduled directory photo refresh failed")]
    private static partial void LogRunFailed(ILogger logger, Exception exception);
}
