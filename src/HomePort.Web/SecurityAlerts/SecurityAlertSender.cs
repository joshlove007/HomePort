using System.Threading.Channels;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>How long to wait before each retry of a failed delivery. Tests register their own.</summary>
internal sealed record SecurityAlertRetry(IReadOnlyList<TimeSpan> Delays)
{
    public static SecurityAlertRetry Default { get; } = new([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)]);
}

/// <summary>
/// Delivers queued alerts in the background through every channel that's on, a few at a time, retrying failures with
/// backoff. The queue is bounded: when it's full an alert is dropped and logged, never anyone held up. Every delivery
/// is listed for the Security alerts page; one that failed for good is audited too (channel and reason, no payload).
/// </summary>
internal sealed partial class SecurityAlertSender(
    IServiceScopeFactory scopes, TimeProvider time, SecurityAlertRetry retry, ILogger<SecurityAlertSender> logger) : BackgroundService
{
    public const int Capacity = 100;
    public const string FailedAction = "alerts.delivery-failed";

    private const int Parallel = 4;
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private readonly Channel<SecurityAlert> _queue = Channel.CreateBounded<SecurityAlert>(new BoundedChannelOptions(Capacity) { SingleReader = true });
    private readonly SemaphoreSlim _running = new(Parallel, Parallel);

    /// <summary>Queues <paramref name="alert"/>; false (and logged) when the queue is full.</summary>
    public bool TryQueue(SecurityAlert alert)
    {
        if (_queue.Writer.TryWrite(alert))
        {
            return true;
        }

        LogQueueFull(logger, SecurityAlert.Key(alert.Event));
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await _running.WaitAsync(stoppingToken);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await DeliverAsync(alert, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        if (!stoppingToken.IsCancellationRequested)
                        {
                            LogDeliveryCrashed(logger, exception.GetType().Name);
                        }
                    }
                    finally
                    {
                        _running.Release();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Sends <paramref name="alert"/> through every channel that's on now, each with its retries, and records the outcome.</summary>
    public async Task DeliverAsync(SecurityAlert alert, CancellationToken cancellationToken)
    {
        SecurityAlertSettings settings;
        await using (var scope = scopes.CreateAsyncScope())
        {
            settings = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken);
        }

        await Task.WhenAll(SecurityAlertChannels.Enabled(settings).Select(channel => DeliverAsync(channel, alert, settings, cancellationToken)));
    }

    private async Task DeliverAsync(AlertChannel channel, SecurityAlert alert, SecurityAlertSettings settings, CancellationToken cancellationToken)
    {
        var attempts = 0;
        ChannelResult result;
        while (true)
        {
            attempts++;
            await using (var scope = scopes.CreateAsyncScope())
            {
                result = await scope.ServiceProvider.GetRequiredService<SecurityAlertChannels>().SendAsync(channel, alert, settings, cancellationToken);
            }

            if (result.Delivered || !result.Retry || attempts > retry.Delays.Count)
            {
                break;
            }

            await Task.Delay(retry.Delays[attempts - 1], time, cancellationToken);
        }

        await RecordAsync(scopes, time, channel, alert, result, attempts, audit: !result.Delivered, cancellationToken);
    }

    /// <summary>Lists a delivery for the page and, when <paramref name="audit"/>, audits its failure. Deliveries older than 30 days go.</summary>
    internal static async Task RecordAsync(
        IServiceScopeFactory scopes, TimeProvider time, AlertChannel channel, SecurityAlert alert, ChannelResult result, int attempts, bool audit, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        var detail = result.Detail.Length > 200 ? result.Detail[..200] : result.Detail;
        db.SecurityAlertDeliveries.Add(new SecurityAlertDelivery
        {
            Time = now,
            Event = SecurityAlert.Key(alert.Event),
            Title = alert.Title.Length > 200 ? alert.Title[..200] : alert.Title,
            Channel = SecurityAlertChannels.Name(channel),
            Delivered = result.Delivered,
            Attempts = attempts,
            Detail = detail,
        });
        if (audit)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                Action = FailedAction,
                Detail = $"{SecurityAlertChannels.Words(channel)}, {SecurityAlert.Words(alert.Event).ToLowerInvariant()} alert: {detail} " +
                         $"after {attempts.ToString(System.Globalization.CultureInfo.InvariantCulture)} attempt(s)",
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        var cutoff = now - Keep;
        await db.SecurityAlertDeliveries.Where(d => d.Time < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 2111, Level = LogLevel.Warning, Message = "The security alert queue is full; a {Event} alert wasn't sent")]
    private static partial void LogQueueFull(ILogger logger, string @event);

    [LoggerMessage(EventId = 2112, Level = LogLevel.Error, Message = "Delivering a security alert failed ({Exception})")]
    private static partial void LogDeliveryCrashed(ILogger logger, string exception);
}
