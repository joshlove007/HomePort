using HomePort.Data;
using HomePort.Web.Logbook;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Logbook;

public sealed class LogbookRetentionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Entries_older_than_the_retention_go_and_each_delete_is_audited()
    {
        await using var factory = new HomePortFactory();
        // Later than HomePort's first year: what's from before HomePort has no real date (UndatedEntries).
        var now = new DateTime(2028, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        await factory.UpdateAsync(async db =>
        {
            db.LogbookEntries.AddRange(
                Entry("old", now.AddDays(-366), now.AddDays(-366)),
                Entry("late", now.AddDays(-366), now.AddDays(-364)),
                Entry("new", now.AddDays(-364), now.AddDays(-364)));
            await db.SaveChangesAsync(Cancel);
            Assert.Equal(1, await LogbookRetention.PruneAsync(db, TimeProvider.System, now, Cancel));
        });

        Assert.Equal(["late", "new"], await factory.QueryAsync(db => db.LogbookEntries.Select(e => e.EventId).Order().ToListAsync(Cancel)));
        Assert.Equal("1 entry(ies) older than 365 day(s)",
            await factory.QueryAsync(db => db.AuditLog.Where(e => e.Action == "logbook.prune").Select(e => e.Detail).SingleAsync(Cancel)));
    }

    private static LogbookEntry Entry(string id, DateTime time, DateTime received) => new()
    {
        Source = "rigging://" + new string('a', 32), EventId = id, Type = "io.rigging.test.unknown.v1", Time = time, Received = received,
        Severity = "info", Body = "{}"u8.ToArray(), KeyId = "k", Signature = "s",
    };
}
