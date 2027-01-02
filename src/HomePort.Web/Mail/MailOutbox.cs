using System.Threading.Channels;

namespace HomePort.Web.Mail;

/// <summary>
/// Work that sends email, done in the background one item at a time, each in its own scope. Pages that must answer
/// the same way whether or not an email goes out (password reset requests) queue the whole job here, lookup included,
/// so neither their answer nor its timing tells anyone whether an account exists. Copies to a person's further addresses
/// (<see cref="AccountMail"/>) wait in a queue of their own, so a long list never holds up anyone's first email. The
/// queues are bounded: when one is full the work is dropped (and logged), never the request held up.
/// </summary>
internal sealed partial class MailOutbox(IServiceScopeFactory scopes, ILogger<MailOutbox> logger) : BackgroundService
{
    public const int Capacity = 200;

    private readonly Channel<Func<IServiceProvider, CancellationToken, Task>> _queue = Bounded();
    private readonly Channel<Func<IServiceProvider, CancellationToken, Task>> _copies = Bounded();

    /// <summary>Queues <paramref name="work"/>; false (and logged) when the queue is full.</summary>
    public bool TryQueue(Func<IServiceProvider, CancellationToken, Task> work) => TryWrite(_queue, work);

    /// <summary><see cref="TryQueue"/> for the copies to further addresses.</summary>
    public bool TryQueueCopies(Func<IServiceProvider, CancellationToken, Task> work) => TryWrite(_copies, work);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunAsync(_queue.Reader, stoppingToken), RunAsync(_copies.Reader, stoppingToken));

    private static Channel<Func<IServiceProvider, CancellationToken, Task>> Bounded() =>
        Channel.CreateBounded<Func<IServiceProvider, CancellationToken, Task>>(new BoundedChannelOptions(Capacity) { SingleReader = true });

    private bool TryWrite(Channel<Func<IServiceProvider, CancellationToken, Task>> queue, Func<IServiceProvider, CancellationToken, Task> work)
    {
        if (queue.Writer.TryWrite(work))
        {
            return true;
        }

        LogQueueFull(logger);
        return false;
    }

    private async Task RunAsync(ChannelReader<Func<IServiceProvider, CancellationToken, Task>> queue, CancellationToken stoppingToken)
    {
        await foreach (var work in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RunAsync(work, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RunAsync(Func<IServiceProvider, CancellationToken, Task> work, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested || exception is not OperationCanceledException)
        {
            // The type only: messages can carry addresses or server replies.
            LogWorkFailed(logger, exception.GetType().Name);
        }
    }

    /// <summary>The mail server didn't answer in time: <see cref="SendQueuedAsync"/> doesn't wait for it again.</summary>
    public bool ServerSilent { get; set; }

    /// <summary>How many wait to be sent.</summary>
    public int Queued => _queue.Reader.Count + _copies.Reader.Count;

    /// <summary>
    /// Sends what's queued now, for a command that ends before any background work runs. Stops at the first message that the
    /// server doesn't answer, and then <see cref="ServerSilent"/> is set.
    /// </summary>
    public async Task SendQueuedAsync(CancellationToken cancellationToken)
    {
        while (!ServerSilent && (_queue.Reader.TryRead(out var work) || _copies.Reader.TryRead(out work)))
        {
            await RunAsync(work, cancellationToken);
        }
    }

    [LoggerMessage(EventId = 1501, Level = LogLevel.Warning, Message = "The email queue is full; an email wasn't sent")]
    private static partial void LogQueueFull(ILogger logger);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Error, Message = "Queued email work failed ({Exception})")]
    private static partial void LogWorkFailed(ILogger logger, string exception);
}
