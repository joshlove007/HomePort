using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Hosting;

/// <summary>
/// Entries with a date from before there was a HomePort: the server had no clock yet when they were written (one without a
/// battery starts in 1970 until it gets the time). Their age can't be told, so they don't count as old. They're kept as they are
/// for the whole retention period from when the clean-up first saw them, noted per kind as the highest id it saw then. Ones
/// that come during that period get their own after it, so none is kept for less. No new date is made up for them: what an
/// audit entry says stays what was written.
/// </summary>
internal static class UndatedEntries
{
    /// <summary>The day of HomePort's first line of code. Fixed: entries from before an update are older than that version.</summary>
    public static readonly DateTime First = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// For chat messages, which the import brings along with their real dates from Organizr: before its chat existed.
    /// </summary>
    public static readonly DateTime FirstChat = new(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The highest id of the undated entries of this <paramref name="kind"/> whose period is over, so they can go with the old
    /// ones; 0 when none can. <paramref name="ids"/> are those of all its undated entries, and <paramref name="from"/> is what ages
    /// count from (<see cref="CleanUpGuard.CountFromAsync"/>).
    /// </summary>
    public static async Task<long> UpToAsync(HomePortDb db, TimeProvider time, string kind, IQueryable<long> ids, DateTime from, TimeSpan keep, CancellationToken cancellationToken)
    {
        // The clock still isn't right, so nothing can be said about when they were seen either.
        if (from < First)
        {
            return 0;
        }

        var store = new SettingsStore(db, time);
        var section = UndatedSeen.Section + kind;
        var seen = await store.GetAsync<UndatedSeen>(section, cancellationToken);
        if (!await ids.AnyAsync(id => id <= seen.UpTo, cancellationToken))
        {
            // None seen yet, or those are gone: the period of the ones there are now begins.
            if (await ids.MaxAsync(id => (long?)id, cancellationToken) is { } last)
            {
                await store.SaveAsync(section, new UndatedSeen { UpTo = last, Since = from }, cancellationToken);
            }

            return 0;
        }

        if (ClockAhead.IsAhead(seen.Since, from))
        {
            // Noted by a clock that ran ahead.
            seen.Since = from;
            await store.SaveAsync(section, seen, cancellationToken);
        }

        return from - seen.Since >= keep ? seen.UpTo : 0;
    }
}

/// <summary>What <see cref="UndatedEntries"/> remembers for one kind of entry. Nobody sets it.</summary>
internal sealed class UndatedSeen
{
    /// <summary>The kind comes after it.</summary>
    public const string Section = "cleanup.undated.";

    /// <summary>The highest id there was among them.</summary>
    public long UpTo { get; set; }

    /// <summary>When the clean-up first saw them.</summary>
    public DateTime Since { get; set; }
}
