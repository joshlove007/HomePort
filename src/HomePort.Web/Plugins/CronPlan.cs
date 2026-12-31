using HomePort.Web.Hosting;
using HomePort.Web.Users.Avatars;

namespace HomePort.Web.Plugins;

/// <summary>
/// When a plugin's scheduled run is due, for a five-field cron schedule in the server's time zone. It remembers the
/// occurrence it's waiting for, so a timer that wakes late still runs it; after a run, <see cref="Completed"/> moves on
/// to the first occurrence after it (occurrences missed during a long run aren't made up). Turning the schedule off or
/// changing it forgets the pending one.
/// </summary>
internal sealed class CronPlan
{
    private string? _schedule;
    private CronExpression? _cron;
    private DateTimeOffset? _pending;

    // When _pending was worked out: from a clock that ran ahead, it may be far off.
    private DateTimeOffset _asOf;

    /// <summary>True when a run should start now.</summary>
    public bool IsDue(bool enabled, string? schedule, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!enabled || !CronExpression.TryParse(schedule, out var cron))
        {
            (_schedule, _cron, _pending) = (null, null, null);
            return false;
        }

        if (_pending is null || _schedule != schedule || ClockAhead.IsAhead(_asOf, now))
        {
            (_schedule, _cron, _pending, _asOf) = (schedule, cron, cron.Next(now, zone), now);
        }

        if (_pending is { } due && due <= now)
        {
            (_pending, _asOf) = (cron.Next(now, zone), now);
            return true;
        }

        return false;
    }

    public void Completed(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (_cron is not null)
        {
            (_pending, _asOf) = (_cron.Next(now, zone), now);
        }
    }

    public static bool IsValid(string? schedule) => CronExpression.TryParse(schedule, out _);
}
