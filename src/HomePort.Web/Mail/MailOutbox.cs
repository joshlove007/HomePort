using System.Threading.Channels;

namespace HomePort.Web.Mail;

/// <summary>
/// Work that sends email, done in the background one item at a time, each in its own scope. Pages that must answer
/// the same way whether or not an email goes out (password reset requests) queue the whole job here, lookup included,
/// so neither their answer nor its timing tells anyone whether an account exists. The queue is bounded: when it's full
/// the work is dropped (and logged), never the request held up.
/// </summary>
internal sealed partial class MailOutbox(IServiceScopeFactory scopes, ILogger<MailOutbox> logger) : BackgroundService
{
    public const int Capacity = 200;

    private readonly Channel<Func<IServiceProvider, CancellationToken, Task>> _queue =
        Channel.CreateBounded<Func<IServiceProvider, CancellationToken, Task>>(new BoundedChannelOptions(Capacity) { SingleReader = true });

    /// <summary>Queues <paramref name="work"/>; false (and logged) when the queue is full.</summary>
    public bool TryQueue(Func<IServiceProvider, CancellationToken, Task> work)
    {
        if (_queue.Writer.TryWrite(work))
        {
            return true;
        }

        LogQueueFull(logger);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var work in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await work(scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The type only: messages can carry addresses or server replies.
                LogWorkFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(EventId = 1501, Level = LogLevel.Warning, Message = "The email queue is full; an email wasn't sent")]
    private static partial void LogQueueFull(ILogger logger);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Error, Message = "Queued email work failed ({Exception})")]
    private static partial void LogWorkFailed(ILogger logger, string exception);
}
