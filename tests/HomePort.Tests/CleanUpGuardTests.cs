using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>Old entries are only deleted when the clock can be believed (<see cref="CleanUpGuard"/>).</summary>
public sealed class CleanUpGuardTests : IDisposable
{
    private static readonly DateTime Start = new(2028, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly HomePortFactory _factory = new();
    private readonly Clock _clock = new(Start);
    private readonly Lines _log = new();
    private CleanUpGuard _guard;

    public CleanUpGuardTests() => _guard = Started();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _guard.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task On_normal_days_only_what_is_too_old_goes()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));
        await AddAsync("new", Start.AddDays(-300));

        _clock.Run(TimeSpan.FromDays(2));
        await CleanUpAsync();

        Assert.Equal(["new"], await LeftAsync());
        Assert.Empty(_log.Written);
    }

    /// <summary>However long it runs like that: what's old by it can be a real date, such as an imported chat message's.</summary>
    [Theory]
    [InlineData(1970)]
    [InlineData(2025)]
    public async Task Nothing_goes_while_the_clock_is_steady_but_before_HomePort(int year)
    {
        _clock.Now = new DateTime(year, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var day = 0; day < 10; day++)
        {
            Assert.Null(await _guard.CountFromAsync(Ct));
            _clock.Run(TimeSpan.FromDays(1));
        }

        // Put right: a day later it's as usual.
        _clock.Now = Start;
        Assert.Null(await _guard.CountFromAsync(Ct));
        _clock.Run(TimeSpan.FromDays(1));
        Assert.Equal(_clock.Now, await _guard.CountFromAsync(Ct));
    }

    [Fact]
    public async Task After_a_week_switched_off_it_happens_a_day_later()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));

        _clock.Now = Start.AddDays(8);
        await CleanUpAsync();
        // The Logbook and the chat ask right after, and a restart asks early: still no.
        _clock.Run(TimeSpan.FromMinutes(1));
        await CleanUpAsync();
        _clock.Run(TimeSpan.FromHours(20));
        await CleanUpAsync();
        Assert.Equal(["old"], await LeftAsync());
        Assert.Contains("stay for another day", Assert.Single(_log.Written), StringComparison.Ordinal);

        _clock.Run(TimeSpan.FromHours(4));
        await CleanUpAsync();
        Assert.Empty(await LeftAsync());
    }

    [Fact]
    public async Task A_clock_a_year_ahead_that_is_put_right_deletes_nothing_new()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));
        await AddAsync("new", Start.AddDays(-10));

        _clock.Now = Start.AddYears(1);
        await CleanUpAsync();
        Assert.Equal(["new", "old"], await LeftAsync());

        // Right again: that's as far away as before, so it waits once more.
        _clock.Now = Start.AddDays(2);
        await CleanUpAsync();
        Assert.Equal(["new", "old"], await LeftAsync());
        Assert.Equal(2, _log.Written.Count);

        _clock.Run(TimeSpan.FromDays(1));
        await CleanUpAsync();
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task The_first_look_ever_waits_a_day_without_a_word()
    {
        Assert.Null(await _guard.CountFromAsync(Ct));
        _clock.Run(TimeSpan.FromDays(1));
        Assert.Equal(Start.AddDays(1), await _guard.CountFromAsync(Ct));

        Assert.Empty(_log.Written);
    }

    [Fact]
    public async Task A_server_that_is_only_on_now_and_then_cleans_up_as_of_the_start_before()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));
        // Too old by the clock of the third day, not by that of the start before it.
        await AddAsync("nearly", Start.AddDays(6).AddDays(-365).AddHours(-1));

        // The first time it's been off for days, it waits.
        Assert.Null(await LookAsync(3, started: true));
        Assert.Equal(["nearly", "old"], await LeftAsync());

        Assert.Equal(Start.AddDays(3), await LookAsync(6, started: true));
        // The other jobs ask right after, and the audit log's again after a restart.
        Assert.Equal(Start.AddDays(3), await LookAsync(6.01));
        Assert.Equal(Start.AddDays(3), await LookAsync(6.02, started: true));
        Assert.Equal(["nearly"], await LeftAsync());

        Assert.Equal(Start.AddDays(6), await LookAsync(13, started: true));
        Assert.Empty(await LeftAsync());
        Assert.Single(_log.Written);

        // On for a day again: everything as usual.
        _clock.Run(TimeSpan.FromDays(1));
        Assert.Equal(Start.AddDays(14), await CleanUpAsync());
    }

    [Fact]
    public async Task A_clock_far_ahead_at_one_start_deletes_nothing_new_on_a_server_that_is_only_on_now_and_then()
    {
        await TrustedAsync();
        await LookAsync(3, started: true);
        await AddAsync("new", Start.AddDays(5));

        // A year ahead at this start: still only as of the start before.
        Assert.Equal(Start.AddDays(3), await LookAsync(371, started: true));
        // Right again: the clock went back, so it waits, and then once more from that start.
        Assert.Null(await LookAsync(9, started: true));
        Assert.Equal(Start.AddDays(9), await LookAsync(12, started: true));
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task A_clock_that_jumps_ahead_again_while_it_runs_waits_again()
    {
        await TrustedAsync();
        await LookAsync(3, started: true);
        await AddAsync("new", Start.AddDays(5));

        Assert.Equal(Start.AddDays(3), await LookAsync(371, started: true));
        // Further ahead within the same run, when it's really day 6.
        Assert.Null(await LookAsync(374));
        Assert.Null(await LookAsync(374.01));
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task A_second_jump_a_minute_after_a_start_waits_too()
    {
        await TrustedAsync();
        await AddAsync("new", Start.AddDays(-10));

        Assert.Null(await LookAsync(365, started: true));
        Assert.Null(await LookAsync(368 + (1 / 1440.0)));
        Assert.Null(await LookAsync(368 + (2 / 1440.0)));
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task A_server_that_sleeps_for_days_and_never_restarts_keeps_waiting()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));

        foreach (var day in (int[])[3, 6, 9, 12])
        {
            Assert.Null(await LookAsync(day));
        }

        Assert.Equal(["old"], await LeftAsync());

        // On for a day, or started again after that: it goes.
        _clock.Run(TimeSpan.FromDays(1));
        Assert.Equal(Start.AddDays(13), await CleanUpAsync());
        Assert.Empty(await LeftAsync());
    }

    [Fact]
    public async Task The_jobs_share_one_guard_and_only_one_of_them_looks_first()
    {
        Assert.Same(_factory.Services.GetRequiredService<CleanUpGuard>(), _factory.Services.GetRequiredService<CleanUpGuard>());
        await TrustedAsync();
        await LookAsync(3, started: true);

        // All at once at the next start: the same answer for each of them.
        _guard.Dispose();
        _guard = Started();
        _clock.Now = Start.AddDays(6);
        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => _guard.CountFromAsync(Ct), Ct)));
        Assert.All(answers, from => Assert.Equal(Start.AddDays(3), from));

        // Whoever asks next isn't first any more.
        _clock.Now = Start.AddDays(9);
        Assert.All(await Task.WhenAll(_guard.CountFromAsync(Ct), _guard.CountFromAsync(Ct)), from => Assert.Null(from));
    }

    [Fact]
    public async Task A_wait_that_began_with_a_jump_while_it_ran_is_no_time_to_count_from()
    {
        await TrustedAsync();
        await AddAsync("new", Start.AddDays(-10));

        // A year ahead all at once, and still at the next start.
        Assert.Null(await LookAsync(365));
        Assert.Null(await LookAsync(368, started: true));
        Assert.Equal(["new"], await LeftAsync());
        Assert.Equal(2, _log.Written.Count);

        // Put right, and from then on as always.
        Assert.Null(await LookAsync(4, started: true));
        Assert.Equal(Start.AddDays(4), await LookAsync(8, started: true));
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task A_time_to_count_from_that_was_saved_without_how_its_wait_began_is_dropped()
    {
        await AddAsync("old", Start.AddDays(-400));
        await AddAsync("new", Start.AddDays(5));
        // What was saved before, after days 3, 371 and 374 in one run.
        await SavedAsync(new { Looked = Start.AddDays(374), WaitingSince = Start.AddDays(374), CountFrom = Start.AddDays(371) });

        Assert.Null(await LookAsync(374 + (1 / 24.0), started: true));
        Assert.Null(await LookAsync(374 + (2 / 24.0)));
        Assert.Null(await LookAsync(374 + (3 / 24.0), started: true));
        Assert.Equal(["new", "old"], await LeftAsync());

        // Put right: it waits, and the next start cleans up as of this one.
        Assert.Null(await LookAsync(7, started: true));
        Assert.Equal(Start.AddDays(7), await LookAsync(10, started: true));
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task A_server_that_is_only_on_now_and_then_waits_for_one_more_start_after_such_a_saved_time()
    {
        await AddAsync("old", Start.AddDays(-400));
        await SavedAsync(new { Looked = Start.AddDays(6), WaitingSince = Start.AddDays(6), CountFrom = Start.AddDays(3) });

        Assert.Null(await LookAsync(9, started: true));
        Assert.Equal(["old"], await LeftAsync());
        Assert.Equal(Start.AddDays(9), await LookAsync(12, started: true));
        Assert.Empty(await LeftAsync());
    }

    [Fact]
    public async Task A_wait_that_was_saved_without_a_time_to_count_from_goes_on()
    {
        await SavedAsync(new { Looked = Start, WaitingSince = Start });

        await LookAsync(0, started: true);
        _clock.Run(TimeSpan.FromHours(12));
        Assert.Null(await CleanUpAsync());
        _clock.Run(TimeSpan.FromHours(12));
        Assert.Equal(Start.AddDays(1), await CleanUpAsync());
    }

    [Fact]
    public async Task Several_jumps_that_are_each_short_enough_count_together()
    {
        await TrustedAsync();
        await AddAsync("new", Start.AddDays(-355));

        // A day and a half at a time, with a normal day between them.
        Assert.NotNull(await LookAsync(1.5));
        _clock.Run(TimeSpan.FromDays(1));
        Assert.NotNull(await CleanUpAsync());
        foreach (var day in (int[])[4, 8, 12])
        {
            Assert.Null(await LookAsync(day));
        }

        Assert.Equal(["new"], await LeftAsync());

        // There and back is no jump at all.
        _clock.Run(TimeSpan.FromDays(1));
        Assert.NotNull(await CleanUpAsync());
        Assert.NotNull(await LookAsync(14.5));
        Assert.NotNull(await LookAsync(13));
        Assert.NotNull(await LookAsync(14.5));
    }

    [Theory]
    [InlineData(-1.5, 3.0)]
    [InlineData(-1.5, 1.9, 1.5)]
    [InlineData(-1.0, -0.9, 1.5, 1.5)]
    public async Task A_step_back_does_not_hide_the_steps_ahead_after_it(params double[] jumps)
    {
        await TrustedAsync();
        Assert.NotNull(await JumpAsync(jumps[0]));
        foreach (var jump in jumps[1..^1])
        {
            _clock.Run(TimeSpan.FromDays(1));
            Assert.NotNull(await JumpAsync(jump));
        }

        _clock.Run(TimeSpan.FromDays(1));
        Assert.Null(await JumpAsync(jumps[^1]));
    }

    [Fact]
    public async Task A_clock_that_is_put_right_again_and_again_never_waits()
    {
        await TrustedAsync();
        for (var i = 0; i < 30; i++)
        {
            _clock.Run(TimeSpan.FromHours(20));
            Assert.NotNull(await JumpAsync(i % 2 == 0 ? -1.5 : 1.5));
        }

        Assert.Empty(_log.Written);
    }

    // Whatever the clock does, an entry only goes more than two days early after a refusal and a day of running with a clock
    // that kept to within two days. By a start from before (two wrong starts), none made since that start goes at all.
    [Fact]
    public async Task No_order_of_jumps_makes_an_entry_go_more_than_two_days_early()
    {
        var most = CleanUpGuard.MaxGap + TimeSpan.FromMinutes(5);
        var (deleting, waiting) = (0, 0);
        for (var seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            await SavedAsync(new { });
            _guard.Dispose();
            _clock.Now = Start;
            _guard = Started();
            var (ran, off, refused) = (TimeSpan.Zero, TimeSpan.Zero, -1);
            // One entry per look, made right after it: when by the clock, how wrong that was, and how long HomePort had run.
            var made = new List<(DateTime Stamp, TimeSpan Off, TimeSpan Ran)>();
            for (var look = 0; look < 50; look++)
            {
                if (random.Next(8) == 0)
                {
                    _guard.Dispose();
                    _guard = Started();
                }

                var time = TimeSpan.FromDays(random.Next(4) == 0 ? random.NextDouble() : 1);
                var jump = TimeSpan.FromDays(random.Next(3) == 0 ? 0 : (random.NextDouble() * (random.Next(4) == 0 ? 8 : 4)) - (random.Next(4) == 0 ? 4 : 2));
                _clock.Run(time);
                (ran, off) = (ran + time, off + jump);
                var from = await JumpAsync(jump.TotalDays);
                if (from is null)
                {
                    (refused, waiting) = (look, waiting + 1);
                }
                else if (from == _clock.Now)
                {
                    deleting++;
                    for (var i = 0; i < made.Count; i++)
                    {
                        // Back to where it had run for a day: how low the clock was since.
                        var since = made.FindLastIndex(entry => ran - entry.Ran >= CleanUpGuard.Wait - TimeSpan.FromMinutes(5));
                        var waited = i < refused && since >= i && made[since..].TrueForAll(entry => off - entry.Off <= most);
                        Assert.True(off - made[i].Off <= most || waited, $"Seed {seed}, look {look}: the entry of look {i} is {(off - made[i].Off).TotalDays:0.0} days early");
                    }
                }
                else
                {
                    Assert.All(made.Where(entry => entry.Stamp >= from), entry => Assert.True(from - entry.Stamp <= most));
                    Assert.Contains(made, entry => entry.Stamp == from);
                }

                made.Add((_clock.Now, off, ran));
            }
        }

        Assert.True(deleting > 200 && waiting > 200, $"{deleting} looks deleted and {waiting} waited");
    }

    private Task<DateTime?> JumpAsync(double days)
    {
        _clock.Now += TimeSpan.FromDays(days);
        return CleanUpAsync();
    }

    [Fact]
    public async Task What_was_missing_before_a_wait_was_over_still_counts_after_it()
    {
        await TrustedAsync();
        Assert.Null(await LookAsync(3));
        Assert.Null(await LookAsync(4.5));
        _clock.Run(TimeSpan.FromDays(1));
        Assert.NotNull(await CleanUpAsync());

        Assert.Null(await LookAsync(7));
    }

    [Fact]
    public async Task The_wait_goes_by_the_time_it_ran_and_not_by_the_clock()
    {
        await TrustedAsync();
        Assert.Null(await LookAsync(3));

        // The clock says it's over.
        Assert.Null(await LookAsync(4.5));
        _clock.Run(TimeSpan.FromHours(23));
        Assert.Null(await CleanUpAsync());
        _clock.Run(TimeSpan.FromHours(1));
        Assert.NotNull(await CleanUpAsync());
    }

    [Fact]
    public async Task Days_that_it_really_ran_without_a_look_are_no_jump()
    {
        await TrustedAsync();

        _clock.Run(TimeSpan.FromDays(5));

        Assert.Equal(Start.AddDays(5), await CleanUpAsync());
        Assert.Empty(_log.Written);
    }

    [Fact]
    public async Task A_server_that_is_on_for_an_hour_a_day_cleans_up_as_of_a_start_some_days_before()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));
        List<double?> from = [];
        for (var day = 1; day <= 9; day++)
        {
            _guard.Dispose();
            _clock.Now = Start.AddDays(day).AddHours(-1);
            _guard = Started();
            _clock.Run(TimeSpan.FromHours(1));
            from.Add((await CleanUpAsync() - Start)?.TotalDays);
        }

        // Three nights are more than two days off in all.
        Assert.Equal([1, 2, null, null, null, 3, 3, 3, 6], from);
        Assert.Empty(await LeftAsync());
        Assert.Single(_log.Written);
    }

    [Fact]
    public async Task Sent_alerts_and_health_check_results_go_by_the_time_they_are_given()
    {
        await _factory.UpdateAsync(async db =>
        {
            foreach (var days in (int[])[-31, -29])
            {
                db.SecurityAlertDeliveries.Add(new() { Time = Start.AddDays(days), Event = "test", Title = "Test alert", Channel = "email", Detail = $"{days}" });
                db.HealthCheckResults.Add(new() { Time = Start.AddDays(days), Uuid = $"uuid{days}", Name = "Service", Detail = $"{days}" });
            }

            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(1, await _factory.QueryAsync(db => SecurityAlertSender.PruneAsync(db, _clock, Start, Ct)));
        Assert.Equal(1, await _factory.QueryAsync(db => HealthChecksRunner.PruneAsync(db, _clock, Start, Ct)));
        Assert.Equal("-29", await _factory.QueryAsync(db => db.SecurityAlertDeliveries.Select(d => d.Detail).SingleAsync(Ct)));
        Assert.Equal("-29", await _factory.QueryAsync(db => db.HealthCheckResults.Select(r => r.Detail).SingleAsync(Ct)));
    }

    [Fact]
    public async Task The_chat_and_health_check_results_wait_an_hour_after_a_start_and_for_the_guard()
    {
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, _clock).SaveAsync(ChatSettings.Section, new ChatSettings { RetentionDays = 30 }, Ct);
            db.ChatMessages.Add(new ChatMessage { Time = Start.AddDays(-60), Username = "alex", Text = "old" });
            db.HealthCheckResults.Add(new() { Time = Start.AddDays(-60), Uuid = "uuid-old", Name = "Service", Detail = "HTTP 200" });
            await db.SaveChangesAsync(Ct);
        });
        await TrustedAsync();
        using var scheduler = new PluginScheduler(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _guard, _clock, new SchedulerHeartbeat(), NullLogger<PluginScheduler>.Instance);
        async Task<int> LeftAfterAsync(TimeSpan passed)
        {
            _clock.Run(Start + passed - _clock.Now);
            await scheduler.TickAsync(Ct);
            return await _factory.QueryAsync(async db => await db.ChatMessages.CountAsync(Ct) + await db.HealthCheckResults.CountAsync(Ct));
        }

        Assert.Equal(2, await LeftAfterAsync(TimeSpan.FromMinutes(59)));
        Assert.Equal(0, await LeftAfterAsync(TimeSpan.FromMinutes(60)));
    }

    // The guard has been asked daily for a while.
    private async Task TrustedAsync()
    {
        _clock.Now = Start.AddDays(-2);
        await _guard.CountFromAsync(Ct);
        foreach (var _ in (int[])[-1, 0])
        {
            _clock.Run(TimeSpan.FromDays(1));
            await _guard.CountFromAsync(Ct);
        }
    }

    // As an earlier version left it, without what that didn't know.
    private Task SavedAsync<T>(T state)
        where T : class => _factory.UpdateAsync(db => new SettingsStore(db, _clock).SaveAsync(CleanUpClock.Section, state, Ct));

    // What the daily audit job does.
    private async Task<DateTime?> CleanUpAsync()
    {
        var from = await _guard.CountFromAsync(Ct);
        if (from is { } since)
        {
            await _factory.QueryAsync(db => AuditRetention.PruneAsync(db, _clock, since, Ct));
        }

        return from;
    }

    private CleanUpGuard Started() => new(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _clock, _log);

    private Task<DateTime?> LookAsync(double days, bool started = false)
    {
        if (started)
        {
            _guard.Dispose();
            _guard = Started();
        }

        _clock.Now = Start.AddDays(days);
        return CleanUpAsync();
    }

    private Task AddAsync(string name, DateTime time) => _factory.UpdateAsync(async db =>
    {
        db.AuditLog.Add(new AuditEntry { Time = time, Action = "test.entry", Detail = name });
        await db.SaveChangesAsync(Ct);
    });

    private Task<List<string?>> LeftAsync() =>
        _factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == "test.entry").Select(a => a.Detail).OrderBy(d => d).ToListAsync(Ct));

    private sealed class Clock(DateTime now) : TimeProvider
    {
        private TimeSpan _ran;

        public DateTime Now { get; set; } = now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => new(Now);

        // Setting the clock doesn't move it.
        public override long GetTimestamp() => _ran.Ticks;

        /// <summary>Time that really passes.</summary>
        public void Run(TimeSpan time) => (Now, _ran) = (Now + time, _ran + time);
    }

    private sealed class Lines : ILogger<CleanUpGuard>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add(formatter(state, exception));
    }
}
