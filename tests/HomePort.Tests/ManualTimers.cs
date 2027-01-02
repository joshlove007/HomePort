namespace HomePort.Tests;

/// <summary>
/// A clock whose timers only fire when the test says so (<see cref="FireAll"/>); the time itself is the real one unless
/// <see cref="StoppedAt"/> holds it still. Lets a test end a wait, a deadline or a timeout (or keep a cached reading)
/// at the moment it chooses, instead of depending on how fast a busy machine is.
/// </summary>
internal sealed class ManualTimers : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(int Count, TaskCompletionSource Reached)> _waiters = [];

    // UTC ticks of the stopped time, 0 while the clock runs; a long so the app's threads never read it half-written.
    private long _stoppedTicks;

    /// <summary>When set, the time stands still at this instant (until <see cref="Advance"/> moves it).</summary>
    public DateTimeOffset? StoppedAt
    {
        get => Interlocked.Read(ref _stoppedTicks) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        init => _stoppedTicks = value?.UtcTicks ?? 0;
    }

    /// <summary>When set, HomePort's time zone (the container's <c>TZ</c>) instead of the machine's.</summary>
    public TimeZoneInfo? Zone { get; init; }

    public override TimeZoneInfo LocalTimeZone => Zone ?? base.LocalTimeZone;

    public override DateTimeOffset GetUtcNow() => StoppedAt ?? base.GetUtcNow();

    /// <summary>Moves a stopped clock on. Fires nothing: timers only fire when the test says so.</summary>
    public void Advance(TimeSpan by)
    {
        if (Interlocked.Read(ref _stoppedTicks) == 0)
        {
            throw new InvalidOperationException("Only a stopped clock is moved by hand.");
        }

        Interlocked.Add(ref _stoppedTicks, by.Ticks);
    }

    private long _ranOn;

    public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _ranOn);

    /// <summary>Time passes without the clock showing it, as after it was set back.</summary>
    public void RunOn(TimeSpan by) => Interlocked.Add(ref _ranOn, (long)(by.TotalSeconds * TimestampFrequency));

    /// <summary>Timers created so far, fired, disposed or not.</summary>
    public int Count
    {
        get
        {
            lock (_timers)
            {
                return _timers.Count;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(callback, state);
        lock (_timers)
        {
            _timers.Add(timer);
            foreach (var waiter in _waiters.Where(waiter => _timers.Count >= waiter.Count))
            {
                waiter.Reached.TrySetResult();
            }
        }

        return timer;
    }

    /// <summary>Completes once at least <paramref name="count"/> timers have been created.</summary>
    public Task WaitForTimersAsync(int count, CancellationToken cancellationToken)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_timers)
        {
            if (_timers.Count >= count)
            {
                return Task.CompletedTask;
            }

            _waiters.Add((count, reached));
        }

        return reached.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Fires every timer that hasn't been disposed, once.</summary>
    public void FireAll()
    {
        ManualTimer[] timers;
        lock (_timers)
        {
            timers = [.. _timers];
        }

        foreach (var timer in timers)
        {
            timer.Fire();
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private volatile bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

        public void Fire()
        {
            if (!_disposed)
            {
                callback(state);
            }
        }

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
