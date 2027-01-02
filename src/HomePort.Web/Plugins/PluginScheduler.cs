using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.ShuckStop;

namespace HomePort.Web.Plugins;

/// <summary>
/// Runs the HealthChecks and ShuckStop plugins on their cron schedules (server time zone), one run at a time each,
/// and once a day, when <see cref="CleanUpGuard"/> trusts the clock, deletes chat messages past the chat's retention and old HealthChecks results. Settings are read every <see cref="Tick"/>, so
/// changes apply without a restart. Failures are logged by type only and never stop the host.
/// </summary>
internal sealed partial class PluginScheduler(IServiceScopeFactory scopes, CleanUpGuard guard, TimeProvider time, SchedulerHeartbeat heartbeat, ILogger<PluginScheduler> logger) : BackgroundService
{
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan PruneInterval = TimeSpan.FromDays(1);

    private readonly CronPlan _healthChecks = new();
    private readonly CronPlan _shuckStop = new();

    // By the time that really passes, not by the clock, which may be set meanwhile.
    private readonly long _started = time.GetTimestamp();
    private long? _lastPrune;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await heartbeat.WhileAsync(SchedulerHeartbeat.Plugins, time, () => TickAsync(stoppingToken));
                await Task.Delay(Tick, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogTickFailed(logger, exception.GetType().Name);
                await Task.Delay(Tick, time, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        var zone = time.LocalTimeZone;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var settings = await HealthChecksPluginSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
            if (_healthChecks.IsDue(settings.Enabled && settings.CronEnabled, settings.CronSchedule, time.GetUtcNow(), zone))
            {
                try
                {
                    await scope.ServiceProvider.GetRequiredService<HealthChecksRunner>().RunAsync(cancellationToken);
                }
                finally
                {
                    _healthChecks.Completed(time.GetUtcNow(), zone);
                }
            }
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            var settings = await ShuckStopSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
            if (_shuckStop.IsDue(settings.Enabled && settings.CronEnabled, settings.CronSchedule, time.GetUtcNow(), zone))
            {
                try
                {
                    await scope.ServiceProvider.GetRequiredService<ShuckStopRunner>().RunAsync(cancellationToken);
                }
                finally
                {
                    _shuckStop.Completed(time.GetUtcNow(), zone);
                }
            }
        }

        if (_lastPrune is { } last ? time.GetElapsedTime(last) >= PruneInterval : time.GetElapsedTime(_started) >= CleanUpGuard.FirstRun)
        {
            _lastPrune = time.GetTimestamp();
            if (await guard.CountFromAsync(cancellationToken) is not { } from)
            {
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await HealthChecksRunner.PruneAsync(db, time, from, cancellationToken);
            var settings = await ChatSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
            if (await ChatRules.PruneAsync(db, time, settings, from, cancellationToken) is > 0 and var pruned)
            {
                LogChatPruned(logger, pruned);
            }
        }
    }

    [LoggerMessage(EventId = 5320, Level = LogLevel.Error, Message = "A scheduled plugin run failed ({Error})")]
    private static partial void LogTickFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 5321, Level = LogLevel.Information, Message = "Deleted {Count} chat message(s) past the retention")]
    private static partial void LogChatPruned(ILogger logger, int count);
}
