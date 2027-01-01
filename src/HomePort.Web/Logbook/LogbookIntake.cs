using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>
/// Acceptance records a source may have inside the past window: ordinary events, and its critical reserve (§7.2). Tests
/// use smaller ones.
/// </summary>
internal sealed record LogbookCaps(int Ordinary = 100_000, int Critical = 1_000);

/// <summary>Taking a parsed, verified event (docs/logbook-events.md §3 steps 11 to 13 and §7).</summary>
internal static class LogbookIntake
{
    public static readonly TimeSpan PastWindow = TimeSpan.FromDays(7);
    public static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Records the event in one write-locked transaction and answers <c>accepted</c> or <c>duplicate</c>, or why not. The
    /// registration is read again inside, so a revocation that committed meanwhile wins.
    /// </summary>
    public static async Task<(string? Status, LogbookRefusal? Refusal)> AcceptAsync(
        HomePortDb db, LogbookCaps caps, int sourceId, LogbookEvent e, ReadOnlyMemory<byte> body, LogbookSignature signature,
        DateTime received, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await SaveCheck.RefusalAsync(db, cancellationToken) is not null)
        {
            return Refused(StatusCodes.Status401Unauthorized, "auth.token-refused", "The token was refused.");
        }

        var source = await db.LogbookSources.FirstOrDefaultAsync(s => s.Id == sourceId, cancellationToken);
        if (source is not { State: LogbookSourceState.Approved })
        {
            return Refused(StatusCodes.Status403Forbidden, "source-revoked", "An Admin revoked this source.");
        }

        // A source's id is taken once, whichever kind it first came as (§7.2).
        if (await db.LogbookHeartbeats.AnyAsync(h => h.Source == e.Source && h.EventId == e.Id, cancellationToken) ||
            await db.LogbookEntries.AnyAsync(x => x.Source == e.Source && x.EventId == e.Id, cancellationToken))
        {
            return ("duplicate", null);
        }

        var earliest = received - (e.IsHeartbeat ? FutureSkew : PastWindow);
        if (e.Time < earliest)
        {
            return Refused(StatusCodes.Status400BadRequest, "too-old", "The event is older than HomePort takes.");
        }

        if (e.Time > received + FutureSkew)
        {
            return Refused(StatusCodes.Status409Conflict, "time-ahead", "The event's time is more than 5 minutes ahead of HomePort's clock.");
        }

        if (e.IsHeartbeat)
        {
            await db.LogbookHeartbeats.Where(h => h.Source == e.Source && h.Until < received).ExecuteDeleteAsync(cancellationToken);
            db.LogbookHeartbeats.Add(new LogbookHeartbeat { Source = e.Source, EventId = e.Id, Until = e.Time + FutureSkew });
            source.LastHeard = source.LastHeard is { } last && last > received && !ClockAhead.IsAhead(last, received) ? last : received;
            source.Queued = e.Queued;
            if (source.SilentSince is not null)
            {
                source.SilentSince = null;
                db.LogbookEntries.Add(LogbookRotation.Note(source.Source, LogbookSilence.HeardType, "info", received, new { }));
            }
        }
        else
        {
            var critical = e.Critical is not null;
            var since = received - PastWindow;
            // HomePort's own notes (no key) don't use the source's records.
            var recent = await db.LogbookEntries.CountAsync(
                x => x.Source == e.Source && x.Time >= since && (x.Critical != null) == critical && x.KeyId != string.Empty, cancellationToken);
            if (recent >= (critical ? caps.Critical : caps.Ordinary))
            {
                return Refused(StatusCodes.Status503ServiceUnavailable, critical ? "critical-store-full" : "store-full",
                    "This source has too many recent events. Retry later.");
            }

            db.LogbookEntries.Add(new LogbookEntry
            {
                Source = e.Source,
                EventId = e.Id,
                Type = e.Type,
                Subject = e.Subject,
                Time = e.Time,
                Received = received,
                Severity = e.Severity,
                DeliveredBySource = e.Delivered,
                Critical = e.Critical,
                Body = body.ToArray(),
                KeyId = signature.KeyId,
                Signature = signature.Text,
                Notify = e.Severity != "alert" ? LogbookNotify.None : e.Delivered ? LogbookNotify.BySource : LogbookNotify.Pending,
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return ("accepted", null);
    }

    private static (string?, LogbookRefusal?) Refused(int status, string code, string title) => (null, new LogbookRefusal(status, code, title));
}
