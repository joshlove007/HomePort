using System.Globalization;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>The cards' JSON: what's coming up, and what's downloading, formatted for display. No URLs, keys or paths.</summary>
internal static class ArrCards
{
    public const int MaxCardEvents = 20;

    public const int MaxCardDownloads = 25;

    /// <summary>
    /// The upcoming card: today's and later events of the window, by day in HomePort's time zone. When no server could
    /// be read it throws <see cref="HttpRequestException"/> (the card's usual "couldn't be reached" line), unless a key
    /// was refused, which the card says.
    /// </summary>
    public static object Calendar(ArrApp app, CalendarWindow window, ArrResult<CalendarEvent> result)
    {
        if (Problem(app, result) is { } problem)
        {
            return new { title = app.Name, failure = Failure(result), problem, days = Array.Empty<object>() };
        }

        var zone = window.Zone;
        var upcoming = result.Items.Where(e => e.Day(zone) >= window.Today).ToList();
        var days = upcoming
            .Take(MaxCardEvents)
            .GroupBy(e => e.Day(zone))
            .Select(day => new
            {
                label = DayLabel(day.Key, window.Today),
                events = day.Select(e => new
                {
                    title = e.Title,
                    subtitle = e.Subtitle,
                    time = e.AllDay ? null : TimeZoneInfo.ConvertTime(e.StartsAt(zone), zone).ToString("HH:mm", CultureInfo.InvariantCulture),
                    downloaded = e.HasFile,
                    unmonitored = !e.Monitored,
                }).ToList(),
            })
            .ToList();
        var hidden = upcoming.Count - MaxCardEvents;
        var ahead = window.Last.DayNumber - window.Today.DayNumber;
        return new
        {
            title = app.Name,
            problem = Partial(app, result),
            days,
            empty = upcoming.Count == 0,
            emptyText = $"No {app.Items} in the next {ahead} day{(ahead == 1 ? string.Empty : "s")}.",
            more = hidden > 0 ? $"and {hidden} more" : null,
        };
    }

    /// <summary>The queue card. Failures as for <see cref="Calendar"/>.</summary>
    public static object Queue(ArrApp app, ArrResult<ArrQueueItem> result)
    {
        var title = $"{app.Name} queue";
        if (Problem(app, result) is { } problem)
        {
            return new { title, failure = Failure(result), problem, items = Array.Empty<object>() };
        }

        // What the apps said they have in all, so a queue longer than HomePort reads is counted right.
        var hidden = result.Total - Math.Min(result.Items.Count, MaxCardDownloads);
        return new
        {
            title,
            problem = Partial(app, result),
            items = result.Items.Take(MaxCardDownloads).Select(Row).ToList(),
            empty = result.Total == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
        };
    }

    private static object Row(ArrQueueItem item)
    {
        var done = item.Size > 0 ? (item.Size - Math.Min(item.SizeLeft, item.Size)) / (double)item.Size : 0;
        var percent = Math.Clamp(Math.Floor(done * 1000) / 10, 0, 100);
        var kind = Kind(item);
        var state = StateLabel(item);
        return new
        {
            name = item.Title,
            detail = item.Subtitle,
            state,
            alert = Alert(kind, state),
            percent,
            percentText = percent.ToString("0.#", CultureInfo.InvariantCulture) + "%",
            eta = kind == "downloading" ? Eta(item.TimeLeft) : null,
            size = item.Size > 0 ? Bytes(item.Size) : null,
            client = item.DownloadClient,
            error = kind == "error",
            warning = kind == "warning",
            paused = kind == "paused",
        };
    }

    /// <summary>downloading, paused, error, warning or other, from the item's status and tracked state.</summary>
    internal static string Kind(ArrQueueItem item) =>
        Is(item.TrackedDownloadStatus, "error") || Is(item.Status, "failed") || Is(item.TrackedDownloadState, "failed") || Is(item.TrackedDownloadState, "failedPending") ? "error"
        : Is(item.TrackedDownloadStatus, "warning") || Is(item.Status, "warning") ? "warning"
        : Is(item.Status, "paused") ? "paused"
        : Is(item.Status, "downloading") ? "downloading"
        : "other";

    /// <summary>
    /// The tracked download's warning or error in words, so the row doesn't say it by colour alone; null when there's
    /// none or the state already says it ("Failed", "Warning").
    /// </summary>
    internal static string? Alert(string kind, string state) => kind switch
    {
        "error" when state != "Failed" => "Error",
        "warning" when state != "Warning" => "Warning",
        _ => null,
    };

    internal static string StateLabel(ArrQueueItem item)
    {
        if (Is(item.TrackedDownloadState, "importPending"))
        {
            return "Waiting to import";
        }

        if (Is(item.TrackedDownloadState, "importing"))
        {
            return "Importing";
        }

        if (Is(item.TrackedDownloadState, "failedPending") || Is(item.TrackedDownloadState, "failed"))
        {
            return "Failed";
        }

        return item.Status.ToLowerInvariant() switch
        {
            "downloading" => "Downloading",
            "paused" => "Paused",
            "queued" => "Queued",
            "completed" => "Completed",
            "delay" => "Delayed",
            "warning" => "Warning",
            "failed" => "Failed",
            "downloadclientunavailable" => "Client unavailable",
            _ => "Unknown",
        };
    }

    /// <summary>"Today", "Tomorrow", else "Sat 20 Dec".</summary>
    internal static string DayLabel(DateOnly day, DateOnly today) =>
        day == today ? "Today"
        : day == today.AddDays(1) ? "Tomorrow"
        : day.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    /// <summary>"45s", "12m", "2h 5m", "3d 4h" from the app's <c>timeleft</c> (<c>hh:mm:ss</c> or <c>d.hh:mm:ss</c>).</summary>
    internal static string? Eta(string? timeLeft)
    {
        if (!TimeSpan.TryParse(timeLeft, CultureInfo.InvariantCulture, out var time) || time <= TimeSpan.Zero)
        {
            return null;
        }

        return time.TotalDays >= 1 ? $"{(int)time.TotalDays}d {time.Hours}h"
            : time.TotalHours >= 1 ? $"{time.Hours}h {time.Minutes}m"
            : time.TotalMinutes >= 1 ? $"{time.Minutes}m"
            : $"{time.Seconds}s";
    }

    /// <summary>Binary units: 512 B, 1.5 KiB, 2.3 GiB.</summary>
    internal static string Bytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        double value = Math.Max(bytes, 0);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{value.ToString("0", CultureInfo.InvariantCulture)} B"
            : $"{value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>Nothing could be read: a refused or missing key is said on the card, anything else is the usual 502.</summary>
    private static string? Problem<T>(ArrApp app, ArrResult<T> result)
    {
        if (result.AnyOk)
        {
            return null;
        }

        return result.Failure switch
        {
            ArrOutcome.Rejected => $"{app.Name} didn't accept the API key.",
            ArrOutcome.NotConfigured => $"{app.Name} has no API key for its server. Give one key per URL, in the same order.",
            _ => throw new HttpRequestException($"No {app.Name} server could be read."),
        };
    }

    /// <summary>The <see cref="HomepageCardFailure"/> for a result <see cref="Problem"/> reported.</summary>
    private static string Failure<T>(ArrResult<T> result) =>
        result.Failure == ArrOutcome.Rejected ? HomepageCardFailure.Credentials : HomepageCardFailure.Settings;

    private static string? Partial<T>(ArrApp app, ArrResult<T> result) =>
        result.Failed > 0 ? $"{result.Failed} of {result.Servers.Count} {app.Name} servers couldn't be read." : null;

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
