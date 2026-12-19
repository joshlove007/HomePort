using System.Globalization;
using HomePort.Integrations.EmbyLiveTv;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.EmbyLiveTv;

/// <summary>
/// The Live TV card's JSON and the compat routes' data, worked out at the moment of the request (what's recording now,
/// what's next within <see cref="EmbyLiveTvSettings.DaysShown"/>, what finished last), with times in HomePort's time
/// zone. Names, channels and times only: no ids, paths or addresses.
/// </summary>
internal static class EmbyLiveTvCard
{
    public const string Title = "Emby Live TV";

    /// <summary>What's in progress, scheduled and finished at <paramref name="now"/>.</summary>
    internal sealed record Activity(IReadOnlyList<LiveTvEntry> Recording, IReadOnlyList<LiveTvEntry> Scheduled, IReadOnlyList<LiveTvEntry> Completed);

    private static readonly string[] Skipped = ["Cancelled", "Error", "Completed", "Aborted"];

    public static Activity Sort(LiveTvReading reading, EmbyLiveTvSettings settings, DateTimeOffset now)
    {
        var until = now.AddDays(Math.Clamp(settings.DaysShown, 1, 365));
        var recording = reading.Recordings.Where(r => IsInProgress(r, now))
            .Concat(reading.Timers.Where(t => t.Status == "InProgress" || (t.Status is null && IsInProgress(t, now))))
            .DistinctBy(e => (e.Name, e.Channel, e.Start))
            .OrderBy(e => e.End ?? DateTimeOffset.MaxValue)
            .ToList();
        var scheduled = reading.Timers
            .Where(t => !Skipped.Contains(t.Status) && t.Status != "InProgress" && t.Start is { } start && start > now && start <= until)
            .OrderBy(t => t.Start)
            .ToList();
        var completed = reading.Recordings.Where(r => r.Status == "Completed" || (IsUnfinished(r.Status) && r.End <= now))
            .OrderByDescending(r => r.End ?? r.Start ?? DateTimeOffset.MinValue)
            .ToList();
        return new Activity(recording, scheduled, completed);
    }

    /// <summary>The card. Emby refusing the key is said on the card; any other failure is thrown, the card's usual 502.</summary>
    public static object Build(LiveTvReading reading, EmbyLiveTvSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (reading.Outcome == UpstreamOutcome.Refused)
        {
            return new { title = Title, failure = HomepageCardFailure.Credentials, problem = "Emby didn't accept the API key saved on the Emby page." };
        }

        if (reading.Outcome != UpstreamOutcome.Ok)
        {
            throw new HttpRequestException("Emby's Live TV couldn't be read.");
        }

        var activity = Sort(reading, settings, now);
        var max = Math.Clamp(settings.MaxItems, 1, EmbyLiveTvSettings.MaxListItems);
        var maxCompleted = Math.Clamp(settings.MaxCompletedItems, 0, EmbyLiveTvSettings.MaxListItems);
        var completed = settings.ShowCompleted ? activity.Completed.Take(maxCompleted).ToList() : [];
        var days = Math.Clamp(settings.DaysShown, 1, 365);
        return new
        {
            title = Title,
            ok = true,
            compact = settings.CompactView,
            off = !reading.Enabled,
            summary = $"{activity.Recording.Count} recording · {activity.Scheduled.Count} scheduled · {reading.SeriesTimers} series",
            recording = activity.Recording.Take(max).Select(e => Row(e, settings, now, zone)).ToList(),
            scheduled = activity.Scheduled.Take(max).Select(e => Row(e, settings, now, zone)).ToList(),
            nothingScheduled = activity.Scheduled.Count == 0,
            scheduledEmpty = $"Nothing scheduled in the next {days} day{(days == 1 ? string.Empty : "s")}.",
            showCompleted = completed.Count > 0,
            completed = completed.Select(e => Row(e, settings, now, zone)).ToList(),
        };
    }

    /// <summary><c>/api/v2/homepage/embyLiveTVTracker/stats</c>'s data: the counts.</summary>
    public static object Stats(LiveTvReading reading, EmbyLiveTvSettings settings, DateTimeOffset now)
    {
        var activity = Sort(reading, settings, now);
        return new
        {
            liveTvEnabled = reading.Enabled,
            recording = activity.Recording.Count,
            scheduled = activity.Scheduled.Count,
            seriesRecordings = reading.SeriesTimers,
            completed = activity.Completed.Count,
            daysShown = Math.Clamp(settings.DaysShown, 1, 365),
        };
    }

    /// <summary><c>/api/v2/homepage/embyLiveTVTracker/activity</c>'s data: the lists, with UTC times, cut as the card cuts them.</summary>
    public static object ActivityData(LiveTvReading reading, EmbyLiveTvSettings settings, DateTimeOffset now)
    {
        var activity = Sort(reading, settings, now);
        var max = Math.Clamp(settings.MaxItems, 1, EmbyLiveTvSettings.MaxListItems);
        return new
        {
            recording = activity.Recording.Take(max).Select(Plain).ToList(),
            scheduled = activity.Scheduled.Take(max).Select(Plain).ToList(),
            completed = settings.ShowCompleted ? activity.Completed.Take(Math.Clamp(settings.MaxCompletedItems, 0, EmbyLiveTvSettings.MaxListItems)).Select(Plain).ToList() : [],
        };
    }

    private static object Plain(LiveTvEntry e) => new
    {
        name = e.Name,
        episodeTitle = e.EpisodeTitle,
        channel = e.Channel,
        start = e.Start is { } start ? CalendarEvent.InstantText(start) : null,
        end = e.End is { } end ? CalendarEvent.InstantText(end) : null,
        series = e.Series,
    };

    private static object Row(LiveTvEntry e, EmbyLiveTvSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        var detail = settings.ShowSeriesInfo ? e.EpisodeTitle : null;
        var meta = settings.CompactView ? null : string.Join(" · ", new[] { e.Channel, When(e, now, zone), settings.ShowDuration ? Duration(e) : null }.OfType<string>());
        return new
        {
            name = e.Name,
            detail,
            meta = string.IsNullOrEmpty(meta) ? null : meta,
            series = settings.ShowSeriesInfo && e.Series,
        };
    }

    /// <summary>"Today 20:00", "Tomorrow 06:30", "Sat 20 Dec 21:00" in <paramref name="zone"/>.</summary>
    internal static string? When(LiveTvEntry e, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (e.Start is not { } start)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(start, zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return $"{ArrCards.DayLabel(DateOnly.FromDateTime(local.DateTime), today)} {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>"45m", "1h 30m".</summary>
    internal static string? Duration(LiveTvEntry e)
    {
        if (e.Start is not { } start || e.End is not { } end || end <= start || end - start > TimeSpan.FromDays(2))
        {
            return null;
        }

        var length = end - start;
        return length.TotalHours >= 1
            ? (length.Minutes > 0 ? $"{(int)length.TotalHours}h {length.Minutes}m" : $"{(int)length.TotalHours}h")
            : $"{Math.Max(1, length.Minutes)}m";
    }

    /// <summary>Recording now: Emby says so and its end hasn't passed, or Emby gives no status and now is within its times.</summary>
    private static bool IsInProgress(LiveTvEntry e, DateTimeOffset now) =>
        (e.Status == "InProgress" && !(e.End <= now)) || (e.Status is null or "" && e.Start <= now && now < e.End);

    /// <summary>
    /// A status that isn't final yet (none, new, in progress), so a recording whose end has passed counts as finished.
    /// A final one (cancelled, error, aborted...) never does: it didn't record.
    /// </summary>
    private static bool IsUnfinished(string? status) => status is null or "" or "New" or "InProgress" or "ConflictedOk";
}
