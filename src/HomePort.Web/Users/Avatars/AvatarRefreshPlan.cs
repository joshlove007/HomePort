namespace HomePort.Web.Users.Avatars;

/// <summary>
/// When the scheduled refresh runs. It remembers the occurrence it's waiting for across polls, so a timer that wakes a
/// little late still runs it instead of skipping to the next one. Once a run is over, <see cref="Completed"/> moves on
/// to the first occurrence after it, so occurrences that passed during a long run aren't made up. Turning the refresh
/// off or changing the schedule forgets the pending one.
/// </summary>
internal sealed class AvatarRefreshPlan
{
    private string? _schedule;
    private CronExpression? _cron;
    private DateTimeOffset? _pending;

    /// <summary>Null when the refresh should run now (the next occurrence is then pending); otherwise how long to wait before polling again.</summary>
    public TimeSpan? Poll(AvatarSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!settings.Sync || !settings.CronEnabled || !CronExpression.TryParse(settings.CronSchedule, out var cron))
        {
            (_schedule, _cron, _pending) = (null, null, null);
            return AvatarRefreshService.CheckInterval;
        }

        if (_pending is null || _schedule != settings.CronSchedule)
        {
            (_schedule, _cron, _pending) = (settings.CronSchedule, cron, cron.Next(now, zone));
        }

        if (_pending is not { } due)
        {
            return AvatarRefreshService.CheckInterval;
        }

        if (due <= now)
        {
            // One run for however many occurrences passed while the timer slept; Completed moves on from the run's end.
            _pending = cron.Next(now, zone);
            return null;
        }

        var wait = due - now;
        return wait < AvatarRefreshService.CheckInterval ? wait : AvatarRefreshService.CheckInterval;
    }

    /// <summary>A run (successful or not) ended at <paramref name="now"/>: the next one is the first occurrence after that.</summary>
    public void Completed(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (_cron is not null)
        {
            _pending = _cron.Next(now, zone);
        }
    }
}
