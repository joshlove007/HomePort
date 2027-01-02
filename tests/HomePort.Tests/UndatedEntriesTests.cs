using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Hosting;
using HomePort.Web.Logbook;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

/// <summary>What was written while the server had no clock yet isn't old (<see cref="UndatedEntries"/>).</summary>
public sealed class UndatedEntriesTests : IDisposable
{
    private static readonly DateTime NoClock = new(1970, 1, 1, 0, 4, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2028, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly HomePortFactory _factory = new();

    public static TheoryData<string> Kinds => ["audit", "logbook", "chat", "healthchecks", "alerts"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task They_stay_for_a_whole_period_from_when_they_are_first_seen(string kind)
    {
        await AddAsync(kind, "undated", NoClock);
        await AddAsync(kind, "undated too", UndatedEntries.FirstChat.AddSeconds(-1));
        await AddAsync(kind, "old", Start.AddDays(-31));

        await CleanUpAsync(kind, Start);
        Assert.Equal(["undated", "undated too"], await LeftAsync(kind));

        // Written by a start without a clock on the way: it has its own period.
        await AddAsync(kind, "later", NoClock);
        await CleanUpAsync(kind, Start.AddDays(29.9));
        Assert.Equal(["later", "undated", "undated too"], await LeftAsync(kind));

        await CleanUpAsync(kind, Start.AddDays(30));
        Assert.Equal(["later"], await LeftAsync(kind));

        await CleanUpAsync(kind, Start.AddDays(31));
        await CleanUpAsync(kind, Start.AddDays(60.9));
        Assert.Equal(["later"], await LeftAsync(kind));
        await CleanUpAsync(kind, Start.AddDays(61));
        Assert.Empty(await LeftAsync(kind));
    }

    /// <summary>A server that's off for long cleans up as of the start before. What it only sees now still gets its whole period.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Their_period_begins_when_they_are_seen_also_when_ages_count_from_an_earlier_start(string kind)
    {
        await AddAsync(kind, "undated", NoClock);

        await CleanUpAsync(kind, Start.AddDays(60), from: Start);
        await CleanUpAsync(kind, Start.AddDays(61));
        await CleanUpAsync(kind, Start.AddDays(89));
        // By the clock it's over, but not as of the start before.
        await CleanUpAsync(kind, Start.AddDays(95), from: Start.AddDays(80));
        Assert.Equal(["undated"], await LeftAsync(kind));

        await CleanUpAsync(kind, Start.AddDays(95));
        Assert.Empty(await LeftAsync(kind));
    }

    [Fact]
    public async Task A_period_that_began_by_a_clock_that_ran_ahead_begins_again()
    {
        await AddAsync("audit", "undated", NoClock);
        await CleanUpAsync("audit", Start.AddYears(20));

        await CleanUpAsync("audit", Start);
        await CleanUpAsync("audit", Start.AddDays(29));
        Assert.Equal(["undated"], await LeftAsync("audit"));
        await CleanUpAsync("audit", Start.AddDays(30));
        Assert.Empty(await LeftAsync("audit"));
    }

    [Fact]
    public async Task Chat_messages_from_Organizr_go_by_their_real_dates()
    {
        await AddAsync("chat", "imported", new DateTime(2021, 5, 1, 0, 0, 0, DateTimeKind.Utc));

        await CleanUpAsync("chat", Start);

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

        await CleanUpAsync("logbook", Start);

        Assert.Equal(["received without one, new", "sender without a clock, new"], await LeftAsync("logbook"));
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

    // Everything is kept for 30 days here. Each time in a context of its own, as after a restart.
    private Task CleanUpAsync(string kind, DateTime now, DateTime? from = null) => _factory.UpdateAsync(async db =>
    {
        var time = new At(now);
        var since = from ?? now;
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

    private Task<List<string>> LeftAsync(string kind) => _factory.QueryAsync(db => (kind switch
    {
        "audit" => db.AuditLog.Where(a => a.Action == "test").Select(a => a.Detail!),
        "logbook" => db.LogbookEntries.Select(e => e.EventId),
        "chat" => db.ChatMessages.Select(m => m.Text),
        "healthchecks" => db.HealthCheckResults.Select(r => r.Detail),
        _ => db.SecurityAlertDeliveries.Select(d => d.Detail!),
    }).Order().ToListAsync(Ct));

    private sealed class At(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
