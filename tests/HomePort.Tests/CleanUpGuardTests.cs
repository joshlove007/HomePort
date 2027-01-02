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
    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly HomePortFactory _factory = new();
    private readonly Clock _clock = new(Start);
    private readonly Lines _log = new();
    private readonly CleanUpGuard _guard;

    public CleanUpGuardTests() => _guard = new CleanUpGuard(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _clock, _log);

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

        _clock.Now = Start.AddDays(2);
        await CleanUpAsync();

        Assert.Equal(["new"], await LeftAsync());
        Assert.Empty(_log.Written);
    }

    [Fact]
    public async Task After_a_week_switched_off_it_happens_a_day_later()
    {
        await TrustedAsync();
        await AddAsync("old", Start.AddDays(-400));

        _clock.Now = Start.AddDays(8);
        await CleanUpAsync();
        // The Logbook and the chat ask right after, and a restart asks early: still no.
        _clock.Now = Start.AddDays(8).AddMinutes(1);
        await CleanUpAsync();
        _clock.Now = Start.AddDays(8).AddHours(20);
        await CleanUpAsync();
        Assert.Equal(["old"], await LeftAsync());
        Assert.Contains("stay for another day", Assert.Single(_log.Written), StringComparison.Ordinal);

        _clock.Now = Start.AddDays(9);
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

        _clock.Now = Start.AddDays(3);
        await CleanUpAsync();
        Assert.Equal(["new"], await LeftAsync());
    }

    [Fact]
    public async Task The_first_look_ever_waits_a_day_without_a_word()
    {
        Assert.Null(await _guard.CountFromAsync(Ct));
        _clock.Now = Start.AddDays(1);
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
        Assert.Null(await LookAsync(3));
        Assert.Equal(["nearly", "old"], await LeftAsync());

        Assert.Equal(Start.AddDays(3), await LookAsync(6));
        // The other jobs ask right after, and the audit log's again after a restart.
        Assert.Equal(Start.AddDays(3), await LookAsync(6.01));
        Assert.Equal(["nearly"], await LeftAsync());

        Assert.Equal(Start.AddDays(6), await LookAsync(13));
        Assert.Empty(await LeftAsync());
        Assert.Single(_log.Written);

        // On for a day again: everything as usual.
        Assert.Equal(Start.AddDays(14), await LookAsync(14));
    }

    [Fact]
    public async Task A_clock_far_ahead_at_one_start_deletes_nothing_new_on_a_server_that_is_only_on_now_and_then()
    {
        await TrustedAsync();
        await LookAsync(3);
        await AddAsync("new", Start.AddDays(5));

        // A year ahead at this start: still only as of the start before.
        Assert.Equal(Start.AddDays(3), await LookAsync(371));
        // Right again: the clock went back, so it waits, and then once more from that start.
        Assert.Null(await LookAsync(9));
        Assert.Equal(Start.AddDays(9), await LookAsync(12));
        Assert.Equal(["new"], await LeftAsync());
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

        Assert.Equal(1, await _factory.QueryAsync(db => SecurityAlertSender.PruneAsync(db, Start, Ct)));
        Assert.Equal(1, await _factory.QueryAsync(db => HealthChecksRunner.PruneAsync(db, Start, Ct)));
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
        using var scheduler = new PluginScheduler(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _guard, _clock, new SchedulerHeartbeat(), NullLogger<PluginScheduler>.Instance);
        async Task<int> LeftAfterAsync(TimeSpan passed)
        {
            _clock.Now = Start + passed;
            await scheduler.TickAsync(Ct);
            return await _factory.QueryAsync(async db => await db.ChatMessages.CountAsync(Ct) + await db.HealthCheckResults.CountAsync(Ct));
        }

        await TrustedAsync();
        Assert.Equal(2, await LeftAfterAsync(TimeSpan.FromMinutes(59)));
        Assert.Equal(0, await LeftAfterAsync(TimeSpan.FromMinutes(60)));
    }

    // The guard has been asked daily for a while.
    private async Task TrustedAsync()
    {
        foreach (var days in (int[])[-2, -1, 0])
        {
            _clock.Now = Start.AddDays(days);
            await _guard.CountFromAsync(Ct);
        }
    }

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

    private Task<DateTime?> LookAsync(double days)
    {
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
        public DateTime Now { get; set; } = now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => new(Now);

        public override long GetTimestamp() => Now.Ticks;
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
