using HomePort.Data;

namespace HomePort.Web.Hosting;

/// <summary>
/// Asked before anything is deleted for its age (audit and Logbook entries, chat messages, HealthChecks results, sent alerts), because a server whose clock is wrong (often
/// just after it starts) would take new ones for old, and deleting can't be undone. It keeps the time it was last asked, and
/// compares how far the clock went since with the time HomePort was really running, by a timer that setting the clock doesn't
/// move. It adds the differences up, and when the clock is more than <see cref="MaxGap"/> ahead of the furthest back it has been
/// (so a step back never hides the steps ahead after it), or as much behind the furthest ahead, nothing is deleted until HomePort
/// has run for <see cref="Wait"/>, over several starts if need be. A server
/// that was really off for a week only cleans up a day later. One that's never on for that long
/// cleans up as of an earlier start: a clock that only went on since then was right enough.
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

    // Where the timer was at the last look, or at the start.
    private long _timer = time.GetTimestamp();

    /// <summary>
    /// The time to count ages from: now when the clock can be trusted, or an earlier time, and never one before
    /// <see cref="UndatedEntries.First"/>. Null when nothing may be deleted;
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
            var timer = time.GetTimestamp();
            var ran = time.GetElapsedTime(_timer, timer);
            if (state.Looked is { } before)
            {
                state.Gap += now - before - ran;
                state.Lowest = state.Gap < state.Lowest ? state.Gap : state.Lowest;
                state.Highest = state.Gap > state.Highest ? state.Gap : state.Highest;
                state.Ran += ran;
            }

            // How far ahead of an entry's time the clock can be now, and how far behind.
            var (ahead, behind) = (state.Gap - state.Lowest, state.Highest - state.Gap);
            if (state is { CountFrom: not null, SinceStart: false })
            {
                // Saved before the guard kept how a wait began, so it can come from a clock that jumped: the wait begins again.
                StartWait(null, first);
            }
            else if (state.Looked is not { } looked)
            {
                // Never asked before: nothing to compare the clock with yet.
                StartWait(null, first);
            }
            else if (first && state.SinceStart && ahead > MaxGap && state.WaitingSince is { } start && looked - start >= -ClockAhead.Slack)
            {
                // Off for days in all before the wait was over, and the clock only went on since it began.
                StartWait(start, true);
            }
            else if (ahead > MaxGap || behind > MaxGap)
            {
                StartWait(null, first);
                LogWaiting(logger, looked, now, Math.Round((ahead > MaxGap ? ahead : -behind).TotalDays, 1));
            }
            // A little early counts: the callers' day can be a moment shorter than the clock's.
            else if (state.WaitingSince is not null && state.Ran >= Wait - ClockAhead.Slack)
            {
                // The gap stays: what was missing before still counts when more comes.
                (state.CountFrom, state.WaitingSince, state.SinceStart) = (null, null, false);
            }

            state.Looked = now;
            await settings.SaveAsync(CleanUpClock.Section, state, cancellationToken);
            _timer = timer;
            var from = state.WaitingSince is null ? now : state.CountFrom;
            // Before there was a HomePort the clock can't be right, however steady it is. That goes for everything that's deleted by age.
            return from < UndatedEntries.First ? null : from;

            void StartWait(DateTime? countFrom, bool sinceStart) =>
                (state.CountFrom, state.WaitingSince, state.SinceStart, state.Gap, state.Lowest, state.Highest, state.Ran) =
                (countFrom, now, sinceStart, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    [LoggerMessage(EventId = 5330, Level = LogLevel.Warning, Message = "Old entries (audit log, Logbook, chat, HealthChecks, sent alerts) stay for another day: the clock was at {Before:u} when HomePort last looked and is at {Now:u} now, in all {Days} days more or less than HomePort ran. The server was off for a while, or its clock is or was wrong")]
    private static partial void LogWaiting(ILogger logger, DateTime before, DateTime now, double days);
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

    /// <summary>How much further the clock went than HomePort ran, since the last wait began: off, asleep, or the clock was set.</summary>
    public TimeSpan Gap { get; set; }

    /// <summary>The least <see cref="Gap"/> has been since then: entries from that time have the earliest times.</summary>
    public TimeSpan Lowest { get; set; }

    /// <summary>The most it has been since then.</summary>
    public TimeSpan Highest { get; set; }

    /// <summary>How long HomePort ran since the last wait began, as far as it was asked.</summary>
    public TimeSpan Ran { get; set; }

    /// <summary>While waiting: an earlier time that ages may be counted from.</summary>
    public DateTime? CountFrom { get; set; }
}
