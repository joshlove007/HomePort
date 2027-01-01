using HomePort.Data;

namespace HomePort.Web.Hosting;

/// <summary>
/// Asked before old audit entries, Logbook entries and chat messages are deleted, because a server whose clock is wrong (often
/// just after it starts) would take new ones for old, and deleting can't be undone. It keeps the time it was last asked: when
/// the clock is more than <see cref="MaxGap"/> away from that, either way, nothing is deleted for <see cref="Wait"/>. A server
/// that was really off for a week only cleans up a day later. The callers ask daily, and not in the <see cref="FirstRun"/>
/// after a start.
/// </summary>
internal sealed partial class CleanUpGuard(IServiceScopeFactory scopes, TimeProvider time, ILogger<CleanUpGuard> logger) : IDisposable
{
    /// <summary>Time for the clock to be set after a start.</summary>
    public static readonly TimeSpan FirstRun = TimeSpan.FromHours(1);

    internal static readonly TimeSpan MaxGap = TimeSpan.FromDays(2);

    internal static readonly TimeSpan Wait = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>Whether the clock can be trusted enough to delete by it now. When not, ask again in a day.</summary>
    public async Task<bool> MayDeleteAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var state = await settings.GetAsync<CleanUpClock>(CleanUpClock.Section, cancellationToken);
            var now = time.GetUtcNow().UtcDateTime;
            if (state.Looked is not { } looked)
            {
                // Never asked before: nothing to compare the clock with yet.
                state.WaitingSince = now;
            }
            else if ((now - looked).Duration() > MaxGap)
            {
                state.WaitingSince = now;
                LogWaiting(logger, looked, now);
            }
            // A little early counts: the callers' day can be a moment shorter than the clock's.
            else if (state.WaitingSince is { } since && now - since >= Wait - ClockAhead.Slack)
            {
                state.WaitingSince = null;
            }

            state.Looked = now;
            await settings.SaveAsync(CleanUpClock.Section, state, cancellationToken);
            return state.WaitingSince is null;
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();

    [LoggerMessage(EventId = 5330, Level = LogLevel.Warning, Message = "Old audit entries, Logbook entries and chat messages stay for another day: the clock was at {Before:u} when HomePort last looked and is at {Now:u} now. The server was off for a while, or its clock is or was wrong")]
    private static partial void LogWaiting(ILogger logger, DateTime before, DateTime now);
}

/// <summary>What <see cref="CleanUpGuard"/> remembers. Nobody sets it.</summary>
internal sealed class CleanUpClock
{
    public const string Section = "cleanup.clock";

    /// <summary>The clock when it was last asked.</summary>
    public DateTime? Looked { get; set; }

    /// <summary>Set while nothing may be deleted.</summary>
    public DateTime? WaitingSince { get; set; }
}
