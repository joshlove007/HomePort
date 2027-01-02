using HomePort.Data;

namespace HomePort.Web.Hosting;

/// <summary>
/// Asked before anything is deleted for its age (audit and Logbook entries, chat messages, HealthChecks results, sent alerts), because a server whose clock is wrong (often
/// just after it starts) would take new ones for old, and deleting can't be undone. It keeps the time it was last asked: when
/// the clock is more than <see cref="MaxGap"/> away from that, either way, nothing is deleted for <see cref="Wait"/>. A server
/// that was really off for a week only cleans up a day later. One that's never on for that long, and off for days in between,
/// cleans up as of an earlier start: a clock that was later again at the next start, by more than a day, was right enough then.
/// That only goes for the first look after each of both starts: a clock that jumps while HomePort runs was set, or the server
/// slept, and those look the same, so it waits.
/// The callers ask daily, and not in the <see cref="FirstRun"/> after a start.
/// </summary>
internal sealed partial class CleanUpGuard(IServiceScopeFactory scopes, TimeProvider time, ILogger<CleanUpGuard> logger) : IDisposable
{
    /// <summary>Time for the clock to be set after a start.</summary>
    public static readonly TimeSpan FirstRun = TimeSpan.FromHours(1);

    internal static readonly TimeSpan MaxGap = TimeSpan.FromDays(2);

    internal static readonly TimeSpan Wait = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _one = new(1, 1);

    // Since this start, by any of the callers: they share one guard. Used under _one.
    private bool _looked;

    /// <summary>
    /// The time to count ages from: now when the clock can be trusted, or an earlier time. Null when nothing may be deleted;
    /// ask again in a day.
    /// </summary>
    public async Task<DateTime?> CountFromAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var state = await settings.GetAsync<CleanUpClock>(CleanUpClock.Section, cancellationToken);
            var now = time.GetUtcNow().UtcDateTime;
            var first = !_looked;
            _looked = true;
            if (state is { CountFrom: not null, SinceStart: false })
            {
                // Saved before the guard kept how a wait began, so it can come from a clock that jumped: the wait begins again.
                (state.CountFrom, state.WaitingSince, state.SinceStart) = (null, now, first);
            }
            else if (state.Looked is not { } looked)
            {
                // Never asked before: nothing to compare the clock with yet.
                (state.WaitingSince, state.SinceStart) = (now, first);
            }
            else if (first && state.SinceStart && now - looked > MaxGap && state.WaitingSince is { } start && looked - start >= -ClockAhead.Slack)
            {
                // Off for days again before the wait was over, and the clock only went on since it began.
                (state.CountFrom, state.WaitingSince) = (start, now);
            }
            else if ((now - looked).Duration() > MaxGap)
            {
                (state.CountFrom, state.WaitingSince, state.SinceStart) = (null, now, first);
                LogWaiting(logger, looked, now);
            }
            // A little early counts: the callers' day can be a moment shorter than the clock's.
            else if (state.WaitingSince is { } since && now - since >= Wait - ClockAhead.Slack)
            {
                (state.CountFrom, state.WaitingSince, state.SinceStart) = (null, null, false);
            }

            state.Looked = now;
            await settings.SaveAsync(CleanUpClock.Section, state, cancellationToken);
            return state.WaitingSince is null ? now : state.CountFrom;
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    [LoggerMessage(EventId = 5330, Level = LogLevel.Warning, Message = "Old entries (audit log, Logbook, chat, HealthChecks, sent alerts) stay for another day: the clock was at {Before:u} when HomePort last looked and is at {Now:u} now. The server was off for a while, or its clock is or was wrong")]
    private static partial void LogWaiting(ILogger logger, DateTime before, DateTime now);
}

/// <summary>What <see cref="CleanUpGuard"/> remembers. Nobody sets it.</summary>
internal sealed class CleanUpClock
{
    public const string Section = "cleanup.clock";

    /// <summary>The clock when it was last asked.</summary>
    public DateTime? Looked { get; set; }

    /// <summary>Set while nothing may be deleted by the clock as it is now.</summary>
    public DateTime? WaitingSince { get; set; }

    /// <summary>Whether the wait began at the first look after a start, and not because the clock jumped while HomePort ran.</summary>
    public bool SinceStart { get; set; }

    /// <summary>While waiting: an earlier time that ages may be counted from.</summary>
    public DateTime? CountFrom { get; set; }
}
