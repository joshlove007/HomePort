using HomePort.Data;
using HomePort.Web.Homepage;

namespace HomePort.Web.Health;

/// <summary>Looks for due credentials (<see cref="CredentialReminders"/>) a few minutes after start and then twice a day.</summary>
internal sealed partial class CredentialReminderWorker(IServiceScopeFactory scopes, TimeProvider time, ILogger<CredentialReminderWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);
    private static readonly TimeSpan FirstLookAfter = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstLookAfter, time, stoppingToken);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                await LookAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task LookAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await CredentialReminders.RemindAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>(),
                services.GetRequiredService<HomepageWidgets>(), time.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The next look tries again; a busy database (a restore, a long import) shouldn't stop the reminders for good.
            LogLookFailed(logger, exception);
        }
    }

    [LoggerMessage(EventId = 2602, Level = LogLevel.Warning, Message = "Couldn't look for credentials due for renewal")]
    private static partial void LogLookFailed(ILogger logger, Exception exception);
}
