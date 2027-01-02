using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Hosting;
using HomePort.Web.Logbook;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>What was written while the server had no clock yet isn't old (<see cref="UndatedEntries"/>).</summary>
public sealed class UndatedEntriesTests : IDisposable
{
    private static readonly DateTime NoClock = new(1970, 1, 1, 0, 4, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2028, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly HomePortFactory _factory = new();

    public static TheoryData<string> Kinds => ["audit", "logbook", "chat", "healthchecks", "alerts"];

    public static TheoryData<string, int, int, int> WrongClocks
    {
        get
        {
            var data = new TheoryData<string, int, int, int>();
            foreach (var kind in Kinds)
            {
                data.Add(kind, 0, 0, 0);
                data.Add(kind, -100, 0, 3);
                data.Add(kind, -100, 10, 13);
                data.Add(kind, 100, 5, 500);
                data.Add(kind, 100, 5, 10);
                data.Add(kind, 7000, 0, 10);
                data.Add(kind, -100, 27, 32);
            }

            return data;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task They_stay_for_a_whole_period_from_when_they_are_first_seen(string kind)
    {
        await AddAsync(kind, "undated", NoClock);
        await AddAsync(kind, "undated too", UndatedEntries.FirstChat.AddSeconds(-1));
        await AddAsync(kind, "old", Start.AddDays(-31));

        await DailyAsync(kind, 0, 1);
        Assert.Equal(["undated", "undated too"], await LeftAsync(kind));

        // Written by a start without a clock on the way: it has its own period.
        await AddAsync(kind, "later", NoClock);
        await DailyAsync(kind, 2, 29);
        Assert.Equal(["later", "undated", "undated too"], await LeftAsync(kind));

        await DailyAsync(kind, 30, 30);
        Assert.Equal(["later"], await LeftAsync(kind));

        await DailyAsync(kind, 31, 60);
        Assert.Equal(["later"], await LeftAsync(kind));
        await DailyAsync(kind, 61, 61);
        Assert.Empty(await LeftAsync(kind));
    }

    /// <summary>
    /// With the guard, a look a day, and a clock that's wrong by <paramref name="off"/> days from day <paramref name="wrong"/>
    /// until day <paramref name="right"/>. The guard believes one that stays wrong.
    /// </summary>
    [Theory]
    [MemberData(nameof(WrongClocks))]
    public async Task A_clock_thats_set_doesnt_end_their_period(string kind, int off, int wrong, int right)
    {
        await AddAsync(kind, "undated", NoClock);
        var clock = new Clock();
        using var guard = Guard(clock);
        var day = 0;
        for (; day < 60; day++)
        {
            clock.Now = Start.AddDays(day + (day >= wrong && day < right ? off : 0));
            await LookAsync(kind, guard, clock);
            if ((await LeftAsync(kind)).Count == 0)
            {
                break;
            }

            clock.Run(TimeSpan.FromDays(1));
        }

        // The first look only starts the guard, and each time the clock is set it waits for a day or two.
        Assert.InRange(day, 31, 36);
    }

    /// <summary>On for an evening a week: longer, but they do go.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_server_thats_rarely_on_keeps_them_longer_but_not_forever(string kind)
    {
        await AddAsync(kind, "undated", NoClock);
        var week = 0;
        for (; week < 60 && (await LeftAsync(kind)).Count > 0; week++)
        {
            var clock = new Clock { Now = Start.AddDays(7 * week) };
            using var guard = Guard(clock);
            clock.Run(CleanUpGuard.FirstRun);
            await LookAsync(kind, guard, clock);
        }

        Assert.InRange(week, 15, 20);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_stop_between_noting_the_time_and_deleting_loses_nothing(string kind)
    {
        await AddAsync(kind, "undated", NoClock);
        await DailyAsync(kind, 0, 29);
        var table = await _factory.QueryAsync(db => Task.FromResult(db.Model.FindEntityType(Entity(kind))!.GetTableName()!));
        await SqlAsync($"CREATE TRIGGER stop BEFORE DELETE ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'stopped'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => DailyAsync(kind, 30, 30));
        Assert.Equal(["undated"], await LeftAsync(kind));

        // Came after the stop: not part of that period.
        await SqlAsync("DROP TRIGGER stop");
        await AddAsync(kind, "later", NoClock);
        await DailyAsync(kind, 30, 30);

        Assert.Equal(["later"], await LeftAsync(kind));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Two_looks_at_the_same_moment_count_once(string kind)
    {
        await AddAsync(kind, "undated", NoClock);
        for (var day = 0; day < 30; day++)
        {
            await DailyAsync(kind, day, day);
            await DailyAsync(kind, day, day);
        }

        Assert.Equal(["undated"], await LeftAsync(kind));
        await DailyAsync(kind, 30, 30);
        Assert.Empty(await LeftAsync(kind));
    }

    [Fact]
    public async Task Chat_messages_from_Organizr_go_by_their_real_dates()
    {
        await AddAsync("chat", "imported", new DateTime(2021, 5, 1, 0, 0, 0, DateTimeKind.Utc));

        await DailyAsync("chat", 0, 0);

        Assert.Empty(await LeftAsync("chat"));
    }

    [Fact]
    public async Task A_Logbook_entry_with_one_real_date_goes_by_that()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.LogbookEntries.AddRange(
                Logbook("sender without a clock", NoClock, Start.AddDays(-31)),
                Logbook("received without one", Start.AddDays(-31), NoClock),
                Logbook("sender without a clock, new", NoClock, Start.AddDays(-29)),
                Logbook("received without one, new", Start.AddDays(-29), NoClock));
            await db.SaveChangesAsync(Ct);
        });

        await DailyAsync("logbook", 0, 0);

        Assert.Equal(["received without one, new", "sender without a clock, new"], await LeftAsync("logbook"));
    }

    [Fact]
    public async Task Many_received_without_a_clock_go_in_batches_each_with_its_audit_entry()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.LogbookEntries.AddRange(Enumerable.Range(0, 2500).Select(i => Logbook($"old {i}", Start.AddDays(-31), NoClock)));
            db.LogbookEntries.AddRange(Logbook("undated", NoClock, NoClock), Logbook("old, received with one", Start.AddDays(-31), Start.AddDays(-31)));
            await db.SaveChangesAsync(Ct);
        });

        await DailyAsync("logbook", 0, 0);

        Assert.Equal(["undated"], await LeftAsync("logbook"));
        Assert.Equal(["1", "1000", "1000", "500"], await _factory.QueryAsync(async db =>
            (await db.AuditLog.Where(a => a.Action == "logbook.prune").OrderBy(a => a.Id).Select(a => a.Detail!).ToListAsync(Ct)).Select(detail => detail.Split(' ')[0]).ToList()));
    }

    private Task AddAsync(string kind, string name, DateTime time) => _factory.UpdateAsync(async db =>
    {
        db.Add(kind switch
        {
            "audit" => new AuditEntry { Time = time, Action = "test", Detail = name },
            "logbook" => Logbook(name, time, time),
            "chat" => new ChatMessage { Time = time, Username = "alex", Text = name },
            "healthchecks" => new HealthCheckResult { Time = time, Uuid = "uuid", Name = "Service", Detail = name },
            _ => (object)new SecurityAlertDelivery { Time = time, Event = "test", Title = "Test alert", Channel = "email", Detail = name },
        });
        await db.SaveChangesAsync(Ct);
    });

    private static LogbookEntry Logbook(string id, DateTime time, DateTime received) => new()
    {
        Source = "rigging://" + new string('a', 32), EventId = id, Type = "io.rigging.test.unknown.v1", Time = time, Received = received,
        Severity = "info", Body = "{}"u8.ToArray(), KeyId = "k", Signature = "s",
    };

    private async Task DailyAsync(string kind, int first, int last)
    {
        for (var day = first; day <= last; day++)
        {
            var clock = new Clock { Now = Start.AddDays(day) };
            await CleanUpAsync(kind, clock, clock.Now);
        }
    }

    private CleanUpGuard Guard(Clock clock) =>
        new(_factory.Services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<CleanUpGuard>.Instance);

    private async Task LookAsync(string kind, CleanUpGuard guard, Clock clock)
    {
        if (await guard.CountFromAsync(Ct) is { } from)
        {
            await CleanUpAsync(kind, clock, from);
        }
    }

    // Everything is kept for 30 days here. Each time in a context of its own, as after a restart.
    private Task CleanUpAsync(string kind, Clock time, DateTime since) => _factory.UpdateAsync(async db =>
    {
        var store = new SettingsStore(db, time);
        await store.SaveAsync(AuditSettings.Section, new AuditSettings { RetentionDays = 30 }, Ct);
        await store.SaveAsync(LogbookSettings.Section, new LogbookSettings { RetentionDays = 30 }, Ct);
        _ = kind switch
        {
            "audit" => await AuditRetention.PruneAsync(db, time, since, Ct),
            "logbook" => await LogbookRetention.PruneAsync(db, time, since, Ct),
            "chat" => await ChatRules.PruneAsync(db, time, new ChatSettings { RetentionDays = 30 }, since, Ct),
            "healthchecks" => await HealthChecksRunner.PruneAsync(db, time, since, Ct),
            _ => await SecurityAlertSender.PruneAsync(db, time, since, Ct),
        };
    });

    private Task SqlAsync(string sql) => _factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync(sql, Ct));

    private static Type Entity(string kind) => kind switch
    {
        "audit" => typeof(AuditEntry),
        "logbook" => typeof(LogbookEntry),
        "chat" => typeof(ChatMessage),
        "healthchecks" => typeof(HealthCheckResult),
        _ => typeof(SecurityAlertDelivery),
    };

    private Task<List<string>> LeftAsync(string kind) => _factory.QueryAsync(db => (kind switch
    {
        "audit" => db.AuditLog.Where(a => a.Action == "test").Select(a => a.Detail!),
        "logbook" => db.LogbookEntries.Select(e => e.EventId),
        "chat" => db.ChatMessages.Select(m => m.Text),
        "healthchecks" => db.HealthCheckResults.Select(r => r.Detail),
        _ => db.SecurityAlertDeliveries.Select(d => d.Detail!),
    }).Order().ToListAsync(Ct));

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _ran;

        public DateTime Now { get; set; } = Start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => new(Now);

        // Setting the clock doesn't move it.
        public override long GetTimestamp() => _ran.Ticks;

        public void Run(TimeSpan time) => (Now, _ran) = (Now + time, _ran + time);
    }
}
