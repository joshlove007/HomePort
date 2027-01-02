using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Hosting;

/// <summary>
/// Entries with a date from before there was a HomePort: the server had no clock yet when they were written (one without a
/// battery starts in 1970 until it gets the time). Their age can't be told, so they don't count as old. They're kept as they are
/// for the whole retention period from when the clean-up first saw them, noted per kind as the highest id it saw then. Ones
/// that come during that period get their own after it, so none is kept for less. The period is counted from look to look and not
/// from a start date, because that came from a clock that could have been wrong as well. No new date is made up for them: what an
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
    /// The most that one look adds to the period: the clean-up looks daily, and waits a day when the clock jumped. So a jump
    /// hardly counts, and a server that's rarely on keeps them for longer, but not forever.
    /// </summary>
    internal static readonly TimeSpan MostPerLook = TimeSpan.FromDays(2);

    /// <summary>
    /// The highest id of the undated entries of this <paramref name="kind"/> whose period is over, so they can go with the old
    /// ones; 0 when none can. <paramref name="ids"/> are those of all its undated entries. Only asked when <see cref="CleanUpGuard"/>
    /// lets the clean-up go on, so never while the clock is before <see cref="First"/>.
    /// </summary>
    public static async Task<long> UpToAsync(HomePortDb db, TimeProvider time, string kind, IQueryable<long> ids, TimeSpan keep, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var store = new SettingsStore(db, time);
        var section = UndatedSeen.Section + kind;
        var seen = await store.GetAsync<UndatedSeen>(section, cancellationToken);
        if (!await ids.AnyAsync(id => id <= seen.UpTo, cancellationToken))
        {
            // None seen yet, or those are gone: the period of the ones there are now begins.
            if (await ids.MaxAsync(id => (long?)id, cancellationToken) is { } last)
            {
                await store.SaveAsync(section, new UndatedSeen { UpTo = last, Looked = now }, cancellationToken);
            }

            return 0;
        }

        // Nothing for a clock that went back.
        var passed = now - seen.Looked;
        seen.Counted += passed < TimeSpan.Zero ? TimeSpan.Zero : passed > MostPerLook ? MostPerLook : passed;
        seen.Looked = now;
        await store.SaveAsync(section, seen, cancellationToken);
        return seen.Counted >= keep ? seen.UpTo : 0;
    }
}

/// <summary>What <see cref="UndatedEntries"/> remembers for one kind of entry. Nobody sets it.</summary>
internal sealed class UndatedSeen
{
    /// <summary>The kind comes after it.</summary>
    public const string Section = "cleanup.undated.";

    /// <summary>The highest id there was among them.</summary>
    public long UpTo { get; set; }

    /// <summary>How much of their period is over.</summary>
    public TimeSpan Counted { get; set; }

    /// <summary>The clock when the clean-up last looked.</summary>
    public DateTime Looked { get; set; }
}
