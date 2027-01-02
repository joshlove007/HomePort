using HomePort.Web.Dock;

namespace HomePort.Tests.Oidc;

/// <summary>When a list with SHIP's people asks SHIP again, and what it says meanwhile.</summary>
public sealed class ShipCheckTests : IDisposable
{
    private readonly Clock _clock = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly List<(double At, bool Person)> _reads = [];
    private readonly List<(double At, bool Slow, string? Problem)> _shown = [];
    private readonly ShipCheck _check;
    private Func<Task<bool>> _answer = () => Task.FromResult(true);
    private string? _problem;

    public ShipCheckTests()
    {
        // Without a context everything goes on right inside Advance, so there's nothing to wait for.
        SynchronizationContext.SetSynchronizationContext(null);
        _check = new ShipCheck(person =>
        {
            _reads.Add((_clock.Now, person));
            return _answer();
        }, () => _problem, () => _shown.Add((_clock.Now, _check!.IsSlow, _check.Problem)), _clock, _closed.Token);
    }

    public void Dispose()
    {
        _closed.Cancel();
        _closed.Dispose();
    }

    [Fact]
    public void A_ship_that_answers_is_asked_twice_without_a_word()
    {
        var round = _check.CameBackAsync();
        _clock.Advance(60);

        Assert.True(round.IsCompletedSuccessfully);
        Assert.Equal([(0, true), (10.5, false)], _reads);
        Assert.Empty(_shown);
    }

    [Fact]
    public void Only_a_slow_first_answer_shows_and_only_until_it_comes()
    {
        var answer = new TaskCompletionSource<bool>();
        _answer = () => answer.Task;
        _ = _check.CameBackAsync();
        _clock.Advance(0.9);
        Assert.Empty(_shown);
        _clock.Advance(2.1);
        answer.SetResult(true);

        Assert.Equal([(1, true, null), (3, false, null)], _shown);

        // The second read is slow too, and says nothing.
        answer = new();
        _clock.Advance(20);
        Assert.Equal([(0, true), (13.5, false)], _reads);
        Assert.Equal(2, _shown.Count);
    }

    [Fact]
    public void Coming_back_all_the_time_never_puts_the_next_read_off_or_shows_anything()
    {
        _ = _check.CameBackAsync();
        for (var i = 0; i < 100; i++)
        {
            _clock.Advance(0.5);
            Assert.True(_check.CameBackAsync().IsCompletedSuccessfully);
        }

        Assert.Empty(_shown);
        Assert.Equal(5, _reads.Count);
        Assert.All(_reads.Zip(_reads.Skip(1)), pair => Assert.InRange(pair.Second.At - pair.First.At, 9.9, 10.6));

        // What was changed just before the last time is seen, and then it's over.
        _clock.Advance(100);
        Assert.InRange(_reads[^1].At, 60.5, 61);
        Assert.InRange(_reads.Count, 6, 7);
    }

    [Fact]
    public void Coming_back_while_a_slow_answer_shows_doesnt_start_over()
    {
        _answer = () => new TaskCompletionSource<bool>().Task;
        _ = _check.CameBackAsync();
        for (var i = 0; i < 60; i++)
        {
            _clock.Advance(0.5);
            _ = _check.CameBackAsync();
        }

        Assert.Single(_reads);
        Assert.Equal([(1, true, null), (15, false, ShipCheck.Slow)], _shown);
    }

    [Fact]
    public void A_late_answer_takes_the_message_away()
    {
        var answer = new TaskCompletionSource<bool>();
        _answer = () => answer.Task;
        _ = _check.CameBackAsync();
        _clock.Advance(20);
        Assert.Equal(ShipCheck.Slow, _check.Problem);
        answer.SetResult(true);

        Assert.Null(_check.Problem);
        _clock.Advance(20);
        Assert.Equal([0, 30.5], _reads.Select(r => r.At));
    }

    [Fact]
    public void A_problem_shows_once_and_goes_when_ship_answers_again()
    {
        (_answer, _problem) = (() => Task.FromResult(false), "SHIP can't be reached.");
        _ = _check.CameBackAsync();
        _clock.Advance(60);
        Assert.Equal([(0, false, "SHIP can't be reached.")], _shown);

        _answer = () => throw new InvalidOperationException("database is locked");
        _ = _check.CameBackAsync();
        Assert.Equal(ShipCheck.Busy, _check.Problem);
        _clock.Advance(60);

        _answer = () => Task.FromResult(true);
        _ = _check.CameBackAsync();
        Assert.Null(_check.Problem);
    }

    [Fact]
    public void Another_problem_starts_short_again()
    {
        (_answer, _problem) = (() => Task.FromResult(false), "SHIP can't be reached.");
        _ = _check.CameBackAsync();
        _clock.Advance(60);
        _check.ToggleWhole();
        Assert.True(_check.IsWhole);

        _answer = () => throw new InvalidOperationException("database is locked");
        _ = _check.CameBackAsync();

        Assert.Equal(ShipCheck.Busy, _check.Problem);
        Assert.False(_check.IsWhole);
    }

    /// <summary>Somebody may be reading it, also when SHIP took long enough for "Checking for changes" to show.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void The_same_problem_again_stays_open(double after)
    {
        (_answer, _problem) = (() => Task.FromResult(false), "SHIP can't be reached.");
        _ = _check.CameBackAsync();
        _clock.Advance(60);
        _check.ToggleWhole();

        var answer = new TaskCompletionSource<bool>();
        _answer = () => answer.Task;
        _ = _check.CameBackAsync();
        _clock.Advance(after);
        Assert.Equal(after > 0, _check.IsSlow);
        answer.SetResult(false);
        _clock.Advance(60);

        Assert.Equal("SHIP can't be reached.", _check.Problem);
        Assert.True(_check.IsWhole);

        // Gone, and back later: a new one.
        _answer = () => Task.FromResult(true);
        _ = _check.CameBackAsync();
        _clock.Advance(60);
        _answer = () => Task.FromResult(false);
        _ = _check.CameBackAsync();
        Assert.Equal("SHIP can't be reached.", _check.Problem);
        Assert.False(_check.IsWhole);
    }

    [Fact]
    public void A_read_that_worked_by_itself_takes_a_problem_away_once()
    {
        Assert.False(_check.Worked());
        (_answer, _problem) = (() => Task.FromResult(false), "SHIP can't be reached.");
        _ = _check.CameBackAsync();
        _clock.Advance(60);

        Assert.True(_check.Worked());
        Assert.False(_check.Worked());
        Assert.Equal([(0, false, "SHIP can't be reached."), (60, false, null)], _shown);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(5)]
    [InlineData(20)]
    public async Task A_closed_page_is_left_alone(double after)
    {
        var answer = new TaskCompletionSource<bool>();
        _answer = () => answer.Task;
        var round = _check.CameBackAsync();
        _clock.Advance(after);
        var shown = _shown.Count;
        _closed.Cancel();
        answer.SetResult(false);
        _clock.Advance(60);

        await round.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(shown, _shown.Count);
        Assert.Single(_reads);
    }

    /// <summary>Time that only goes on when told, with every timer going off at its own moment.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private long _ticks;

        public double Now => TimeSpan.FromTicks(_ticks).TotalSeconds;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state));
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(double seconds)
        {
            var until = _ticks + TimeSpan.FromSeconds(seconds).Ticks;
            while (_timers.Where(t => t.Due <= until).MinBy(t => t.Due) is { } next)
            {
                _ticks = Math.Max(_ticks, next.Due!.Value);
                next.Due = null;
                next.Ring();
            }

            _ticks = until;
        }

        private sealed class Timer(Clock clock, Action ring) : ITimer
        {
            public long? Due { get; set; }

            public Action Ring => ring;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._ticks + dueTime.Ticks;
                return true;
            }

            public void Dispose() => Due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
