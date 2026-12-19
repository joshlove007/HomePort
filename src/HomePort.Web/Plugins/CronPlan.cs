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

    /// <summary>True when a run should start now.</summary>
    public bool IsDue(bool enabled, string? schedule, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!enabled || !CronExpression.TryParse(schedule, out var cron))
        {
            (_schedule, _cron, _pending) = (null, null, null);
            return false;
        }

        if (_pending is null || _schedule != schedule)
        {
            (_schedule, _cron, _pending) = (schedule, cron, cron.Next(now, zone));
        }

        if (_pending is { } due && due <= now)
        {
            _pending = cron.Next(now, zone);
            return true;
        }

        return false;
    }

    public void Completed(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (_cron is not null)
        {
            _pending = _cron.Next(now, zone);
        }
    }

    public static bool IsValid(string? schedule) => CronExpression.TryParse(schedule, out _);
}
