using System.Collections.Concurrent;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// Records when API tokens were last used, off the request path (like <c>SessionTouches</c> for sessions): a request
/// only notes the token, and this service writes the notes every few seconds. Best-effort; it never decides access.
/// </summary>
internal sealed partial class ApiTokenUsage(IServiceScopeFactory scopes, TimeProvider time, ILogger<ApiTokenUsage> logger) : BackgroundService
{
    public static readonly TimeSpan Precision = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);
    private const int MaxPending = 1_000;

    private readonly ConcurrentDictionary<int, (DateTime Used, string? From)> _pending = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);

    /// <summary>
    /// Notes that token <paramref name="id"/> was used (from <paramref name="from"/>, a client address), unless
    /// <paramref name="lastUsed"/> is recent anyway. Never waits.
    /// </summary>
    public void Note(int id, DateTime? lastUsed, DateTime now, string? from = null)
    {
        if ((lastUsed is { } used && !ClockAhead.HasPassed(Precision, used, now)) || (_pending.Count >= MaxPending && !_pending.ContainsKey(id)))
        {
            return;
        }

        _pending.AddOrUpdate(id, (now, from), (_, noted) => noted.Used > now && !ClockAhead.IsAhead(noted.Used, now) ? noted : (now, from));
    }

    /// <summary>Writes what's noted so far; what fails is noted again for the next round.</summary>
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _flushing.WaitAsync(cancellationToken);
        try
        {
            var batch = new List<(int Id, DateTime Used, string? From)>();
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var noted))
                {
                    batch.Add((id, noted.Used, noted.From));
                }
            }

            var attempted = 0;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                db.Database.SetCommandTimeout(WriteTimeout);
                for (; attempted < batch.Count; attempted++)
                {
                    var (id, used, from) = batch[attempted];
                    var (stale, ahead) = (used - Precision, used + ClockAhead.Slack);
                    await db.ApiTokens
                        .Where(t => t.Id == id && (t.LastUsed == null || t.LastUsed <= stale || t.LastUsed > ahead))
                        .ExecuteUpdateAsync(t => t.SetProperty(x => x.LastUsed, used).SetProperty(x => x.LastUsedFrom, from), cancellationToken);
                }
            }
            finally
            {
                foreach (var (id, used, from) in batch.Skip(attempted))
                {
                    Note(id, null, used, from);
                }
            }
        }
        finally
        {
            _flushing.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stoppingToken);
                await FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                var error = exception.GetType().Name;
                LogWriteFailed(logger, error);
            }
        }

        try
        {
            await FlushAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var error = exception.GetType().Name;
            LogWriteFailed(logger, error);
        }
    }

    [LoggerMessage(EventId = 2400, Level = LogLevel.Debug, Message = "Couldn't record when API tokens were last used ({Error}); trying again with the next batch")]
    private static partial void LogWriteFailed(ILogger logger, string error);
}
