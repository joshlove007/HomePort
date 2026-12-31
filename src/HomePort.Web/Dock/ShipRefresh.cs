using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Web.Dock;

/// <summary>
/// Reads SHIP again when somebody may have changed something there. Whoever asks shares one read, at most one starts every
/// <see cref="Window"/>, and asking while one runs brings one more after it: a read always starts after what it's asked for.
/// </summary>
internal sealed class ShipRefresh(ShipSync sync, TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private Task<bool> _last = Task.FromResult(true);
    private Task<bool>? _waiting;
    private long? _started;

    /// <summary>After every read, whatever it found.</summary>
    public event Action? Updated;

    /// <summary>What to fix when SHIP can't be read, or null.</summary>
    public string? Problem => sync.Status.Problem;

    /// <summary>True when HomePort is up to date with SHIP afterwards.</summary>
    public Task<bool> RequestAsync()
    {
        lock (_lock)
        {
            return _waiting ??= _last = RunAsync(_last);
        }
    }

    private async Task<bool> RunAsync(Task<bool> before)
    {
        // Out of the lock before anything else.
        await Task.Yield();
        await ((Task)before).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_started is { } started && Window - time.GetElapsedTime(started) is { } wait && wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, time);
        }

        lock (_lock)
        {
            _waiting = null;
            _started = time.GetTimestamp();
        }

        // SHIP asked for some rest.
        if (sync.Status.Failure == ShipFeedFailure.Busy && !sync.IsDue)
        {
            return false;
        }

        var done = await sync.ReadAsync(TimeSpan.Zero, CancellationToken.None);
        Updated?.Invoke();
        return done;
    }
}
