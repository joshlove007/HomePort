using System.Collections.Concurrent;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Records that sessions were used ("last seen") off the request path. Writing needs SQLite's writer lock, which an
/// import or another long write can hold for a while, so requests only note the session here (no waiting) and this
/// service writes the notes every few seconds, one update per session, with a short timeout. A write that fails is
/// logged at Debug and retried with the next batch; "last seen" is best-effort and never decides access. Each minute it also
/// ends the sessions that started while the clock ran ahead (<see cref="Sessions.EndAheadAsync"/>).
/// </summary>
internal sealed partial class SessionTouches(IServiceScopeFactory scopes, TimeProvider time, ILogger<SessionTouches> logger) : BackgroundService
{
    /// <summary>"Last seen" is kept to about a minute, so most requests write nothing.</summary>
    public static readonly TimeSpan Precision = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>How long one write may wait for the database.</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Only sessions that were just found valid are noted, but the list stays bounded anyway.</summary>
    public const int MaxPending = 10_000;

    private readonly ConcurrentDictionary<string, DateTime> _pending = new(StringComparer.Ordinal);

    // Never disposed: the worker's final flush can still run after the host disposed this service, and a semaphore that
    // never hands out its wait handle holds nothing the garbage collector can't take care of.
    private readonly SemaphoreSlim _flushing = new(1, 1);
    private long _written;
    private DateTime _aheadEnded = DateTime.MinValue;

    /// <summary>Sessions updated so far (for tests).</summary>
    public long Written => Interlocked.Read(ref _written);

    /// <summary>
    /// Notes that <paramref name="sessionId"/> was used at <paramref name="now"/>, unless <paramref name="lastSeen"/>
    /// (when known) is recent anyway. Never waits.
    /// </summary>
    public void Touch(string sessionId, DateTime? lastSeen, DateTime now)
    {
        if (lastSeen is { } seen && !ClockAhead.HasPassed(Precision, seen, now))
        {
            return;
        }

        Note(sessionId, now);
    }

    /// <summary>
    /// Writes what's noted so far. Returns the number of sessions updated. Flushes run one at a time, so once this
    /// returns, everything noted before it was called has been written or is noted again for the next try (a flush
    /// already running, say the background one, is waited for rather than skipped).
    /// </summary>
    internal async Task<int> FlushAsync(CancellationToken cancellationToken)
    {
        await _flushing.WaitAsync(cancellationToken);
        try
        {
            return await FlushPendingAsync(cancellationToken);
        }
        finally
        {
            _flushing.Release();
        }
    }

    private async Task<int> FlushPendingAsync(CancellationToken cancellationToken)
    {
        if (_pending.IsEmpty)
        {
            return 0;
        }

        var batch = new List<(string Id, DateTime Seen)>();
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var seen))
            {
                batch.Add((id, seen));
            }
        }

        var written = 0;
        var attempted = 0;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            db.Database.SetCommandTimeout(WriteTimeout);
            for (; attempted < batch.Count; attempted++)
            {
                var (id, seen) = batch[attempted];
                var (stale, ahead) = (seen - Precision, seen + ClockAhead.Slack);
                try
                {
                    // Also refuses to move "last seen" backwards (unless it's from a clock that ran ahead) or to write
                    // again within the precision.
                    written += await db.Sessions
                        .Where(s => s.Id == id && (s.LastSeen <= stale || s.LastSeen > ahead))
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeen, seen), cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var error = exception.GetType().Name;
                    LogWriteFailed(logger, error, batch.Count - attempted);
                    break;
                }
            }
        }
        finally
        {
            // Whatever wasn't written (a failure, or cancellation when HomePort stops) is noted again, so the next flush,
            // the final one at shutdown included, still has it. Writing one twice is harmless: see the condition above.
            foreach (var (id, seen) in batch.Skip(attempted))
            {
                Note(id, seen);
            }

            Interlocked.Add(ref _written, written);
        }

        return written;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stoppingToken);
                await EndAheadAsync(stoppingToken);
                await FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Never stop the loop (or the host): "last seen" is best-effort.
                var error = exception.GetType().Name;
                LogWriteFailed(logger, error, _pending.Count);
            }
        }

        try
        {
            // What's left when HomePort stops, still within the short write timeout.
            await FlushAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var error = exception.GetType().Name;
            LogWriteFailed(logger, error, _pending.Count);
        }
    }

    private async Task EndAheadAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!ClockAhead.HasPassed(Precision, _aheadEnded, now))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            db.Database.SetCommandTimeout(WriteTimeout);
            var ended = await Sessions.EndAheadAsync(db, now, cancellationToken);
            _aheadEnded = now;
            if (ended > 0)
            {
                LogEnded(logger, ended);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Tried again with the next round.
            var error = exception.GetType().Name;
            LogEndFailed(logger, error);
        }
    }

    // Keeps the later time when a session is noted twice; a full list only takes sessions it already has.
    private void Note(string sessionId, DateTime seen)
    {
        if (_pending.Count >= MaxPending && !_pending.ContainsKey(sessionId))
        {
            return;
        }

        _pending.AddOrUpdate(sessionId, seen, (_, noted) => noted > seen && !ClockAhead.IsAhead(noted, seen) ? noted : seen);
    }

    [LoggerMessage(EventId = 420, Level = LogLevel.Debug, Message = "Couldn't record when {Count} session(s) were last seen ({Error}); trying again with the next batch")]
    private static partial void LogWriteFailed(ILogger logger, string error, int count);

    [LoggerMessage(EventId = 421, Level = LogLevel.Warning, Message = "Ended {Count} session(s) that started while the server's clock ran ahead; those people sign in again")]
    private static partial void LogEnded(ILogger logger, int count);

    [LoggerMessage(EventId = 422, Level = LogLevel.Debug, Message = "Couldn't end the sessions that started while the clock ran ahead ({Error}); trying again")]
    private static partial void LogEndFailed(ILogger logger, string error);
}
