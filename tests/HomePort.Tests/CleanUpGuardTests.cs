using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.Chat;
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
        Assert.False(await _guard.MayDeleteAsync(Ct));
        _clock.Now = Start.AddDays(1);
        Assert.True(await _guard.MayDeleteAsync(Ct));

        Assert.Empty(_log.Written);
    }

    [Fact]
    public async Task The_chat_waits_an_hour_after_a_start_and_for_the_guard()
    {
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, _clock).SaveAsync(ChatSettings.Section, new ChatSettings { RetentionDays = 30 }, Ct);
            db.ChatMessages.Add(new ChatMessage { Time = Start.AddDays(-60), Username = "alex", Text = "old" });
            await db.SaveChangesAsync(Ct);
        });
        using var scheduler = new PluginScheduler(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _guard, _clock, new SchedulerHeartbeat(), NullLogger<PluginScheduler>.Instance);
        async Task<int> LeftAfterAsync(TimeSpan passed)
        {
            _clock.Now = Start + passed;
            await scheduler.TickAsync(Ct);
            return await _factory.QueryAsync(db => db.ChatMessages.CountAsync(Ct));
        }

        await TrustedAsync();
        Assert.Equal(1, await LeftAfterAsync(TimeSpan.FromMinutes(59)));
        Assert.Equal(0, await LeftAfterAsync(TimeSpan.FromMinutes(60)));
    }

    // The guard has been asked daily for a while.
    private async Task TrustedAsync()
    {
        foreach (var days in (int[])[-2, -1, 0])
        {
            _clock.Now = Start.AddDays(days);
            await _guard.MayDeleteAsync(Ct);
        }
    }

    // What the daily audit job does.
    private async Task CleanUpAsync()
    {
        if (await _guard.MayDeleteAsync(Ct))
        {
            await _factory.QueryAsync(db => AuditRetention.PruneAsync(db, _clock, Ct));
        }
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
