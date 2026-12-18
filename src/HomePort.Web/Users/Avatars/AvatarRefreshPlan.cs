namespace HomePort.Web.Users.Avatars;

/// <summary>
/// When the scheduled refresh runs. It remembers the occurrence it's waiting for across polls, so a timer that wakes a
/// little late still runs it instead of skipping to the next one. Turning the refresh off or changing the schedule
/// forgets it.
/// </summary>
internal sealed class AvatarRefreshPlan
{
    private string? _schedule;
    private DateTimeOffset? _pending;

    /// <summary>Null when the refresh should run now (the next occurrence is then pending); otherwise how long to wait before polling again.</summary>
    public TimeSpan? Poll(AvatarSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!settings.Sync || !settings.CronEnabled || !CronExpression.TryParse(settings.CronSchedule, out var cron))
        {
            (_schedule, _pending) = (null, null);
            return AvatarRefreshService.CheckInterval;
        }

        if (_pending is null || _schedule != settings.CronSchedule)
        {
            (_schedule, _pending) = (settings.CronSchedule, cron.Next(now, zone));
        }

        if (_pending is not { } due)
        {
            return AvatarRefreshService.CheckInterval;
        }

        if (due <= now)
        {
            // Occurrences missed while a run or the machine was busy aren't made up: one run, then the next one from now.
            _pending = cron.Next(now, zone);
            return null;
        }

        var wait = due - now;
        return wait < AvatarRefreshService.CheckInterval ? wait : AvatarRefreshService.CheckInterval;
    }
}
