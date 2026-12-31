using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>Warns once per silence about an approved source that stopped sending heartbeats (docs/logbook-events.md §7.6).</summary>
internal static class LogbookSilence
{
    public const string SilentType = "io.homeport.logbook.source.silent.v1";
    public const string HeardType = "io.homeport.logbook.source.heard.v1";

    public static async Task CheckAsync(HomePortDb db, SettingsStore settings, DateTime now, CancellationToken cancellationToken)
    {
        var after = TimeSpan.FromMinutes((await settings.GetAsync<LogbookSettings>(LogbookSettings.Section, cancellationToken)).SilenceMinutes);
        // Read and changed under the write lock, so a heartbeat taken meanwhile isn't overwritten.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var sources = await db.LogbookSources.Include(s => s.Token)
            .Where(s => s.State == LogbookSourceState.Approved || s.SilentSince != null).ToListAsync(cancellationToken);
        foreach (var source in sources)
        {
            if (!LogbookSources.IsLive(source, now))
            {
                // Ended registrations end their warning, with no note.
                source.SilentSince = null;
            }
            else if (source.State == LogbookSourceState.Approved && (IsAhead(source.LastHeard) || IsAhead(source.Approved)))
            {
                // When it was really heard isn't known any more, so its silence is counted from now.
                source.LastHeard = IsAhead(source.LastHeard) ? now : source.LastHeard;
                source.Approved = IsAhead(source.Approved) ? now : source.Approved;
            }
            else if (source.State == LogbookSourceState.Approved && source.SilentSince is null &&
                     (source.LastHeard > source.Approved ? source.LastHeard : source.Approved) is { } heard && now - heard > after)
            {
                source.SilentSince = now;
                db.LogbookEntries.Add(LogbookRotation.Note(source.Source, SilentType, "warning", now,
                    new { lastHeard = source.LastHeard is { } last ? LogbookEndpoints.Time(last) : "never" }));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        bool IsAhead(DateTime? noted) => noted is { } at && ClockAhead.IsAhead(at, now);
    }
}
