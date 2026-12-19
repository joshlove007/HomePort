using System.Globalization;
using System.Text.Json;
using HomePort.Integrations.JellyStat;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.JellyStat;

/// <summary>
/// The JellyStat card's JSON and the compat routes' data: names, counts and play times only (no ids, file paths, IP
/// addresses or device ids, which JellyStat's answers also carry).
/// </summary>
internal static class JellyStatCard
{
    public const string Title = "JellyStat";

    /// <summary>JellyStat's own page inside the card: its public URL, which is meant for browsers anyway.</summary>
    public static object Iframe(JellyStatSettings settings) => new
    {
        title = Title,
        iframe = Integrations.IntegrationServer.TryNormalize(settings.Url, out var url) ? url.AbsoluteUri : null,
        height = Math.Clamp(settings.IframeHeight, 200, 4000).ToString(CultureInfo.InvariantCulture),
        scrolling = settings.IframeScrolling ? "yes" : "no",
    };

    /// <summary>The native card. A refused key is said on the card; any other failure is thrown, the card's usual 502.</summary>
    public static object Build(JellyStatReading reading, JellyStatSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (reading.Outcome == UpstreamOutcome.Refused)
        {
            return new { title = Title, failure = HomepageCardFailure.Credentials, problem = "JellyStat didn't accept the API key." };
        }

        if (reading.Outcome != UpstreamOutcome.Ok)
        {
            throw new HttpRequestException("JellyStat couldn't be read.");
        }

        var max = Math.Clamp(settings.MaxItems, 1, JellyStatSettings.MaxListItems);
        var top = Math.Clamp(settings.MostWatchedCount, 1, JellyStatSettings.MaxListItems);
        var days = Math.Clamp(settings.Days, 1, JellyStatSettings.MaxDays);
        var watched = new[] { ("Most watched movies", reading.Movies), ("Most watched shows", reading.Shows), ("Most played music", reading.Music) }
            .Where(list => list.Item2 is { Count: > 0 })
            .Select(list => new { heading = list.Item1, items = list.Item2!.Take(top).Select(Count).ToList() })
            .ToList();
        var libraries = reading.Libraries?.Take(max).Select(l => new { name = l.Name, counts = LibraryCounts(l) }).ToList() ?? [];
        var users = reading.Users?.Take(max).Select(Count).ToList() ?? [];
        var recent = reading.Recent?.Take(max).Select(p => new
        {
            title = p.Title,
            who = string.Join(" · ", new[] { p.User, p.Client }.OfType<string>()) is { Length: > 0 } text ? text : null,
            when = When(p.At, now, zone),
            duration = p.Seconds > 0 ? Duration(p.Seconds) : null,
        }).ToList() ?? [];
        return new
        {
            title = Title,
            native = true,
            period = $"Last {days} day{(days == 1 ? string.Empty : "s")}",
            libraries,
            users,
            watched,
            recent,
            empty = libraries.Count == 0 && users.Count == 0 && watched.Count == 0 && recent.Count == 0,
        };
    }

    /// <summary><c>/api/v2/homepage/jellystat</c>'s data (the spec gives no shape).</summary>
    public static object Compat(JellyStatReading reading, JellyStatSettings settings) => new
    {
        libraries = reading.Libraries?.Select(l => new { name = l.Name, type = l.CollectionType, items = l.Items, seasons = l.Seasons, episodes = l.Episodes }).ToList(),
        users = reading.Users?.Select(u => new { name = u.Name, plays = u.Plays }).ToList(),
        mostWatched = new
        {
            movies = reading.Movies?.Select(t => new { name = t.Name, plays = t.Plays }).ToList(),
            shows = reading.Shows?.Select(t => new { name = t.Name, plays = t.Plays }).ToList(),
            music = reading.Music?.Select(t => new { name = t.Name, plays = t.Plays }).ToList(),
        },
        recent = reading.Recent?.Select(p => new { title = p.Title, user = p.User, client = p.Client, date = p.At is { } at ? CalendarEvent.InstantText(at) : null, seconds = p.Seconds }).ToList(),
        options = new { days = settings.Days, displayMode = settings.IsIframe ? JellyStatSettings.Iframe : JellyStatSettings.Native, maxItems = settings.MaxItems },
    };

    /// <summary><c>POST /api/v2/homepage/jellystat/metadata</c>'s data: the item's name and play counts, nothing about its files.</summary>
    public static object? Metadata(JsonElement body)
    {
        var item = body.ValueKind == JsonValueKind.Array ? body.EnumerateArray().FirstOrDefault(row => row.ValueKind == JsonValueKind.Object)
            : body.ValueKind == JsonValueKind.Object ? body
            : default;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new
        {
            name = ArrJson.Text(item, "Name"),
            type = ArrJson.Text(item, "Type"),
            year = ArrJson.Whole(item, "ProductionYear"),
            library = ArrJson.Text(item, "LibraryName"),
            seriesName = ArrJson.Text(item, "SeriesName"),
            plays = JellyStatFeed.Count(item, "times_played"),
            seconds = JellyStatFeed.Count(item, "total_play_time"),
        };
    }

    private static object Count(JellyStatCount count) =>
        new { name = count.Name, plays = count.Plays == 1 ? "1 play" : string.Create(CultureInfo.InvariantCulture, $"{count.Plays:N0} plays") };

    /// <summary>"1,204 movies", "312 shows · 9,876 episodes".</summary>
    internal static string LibraryCounts(JellyStatLibrary library)
    {
        var noun = library.CollectionType switch
        {
            "movies" => "movies",
            "tvshows" => "shows",
            "music" => "artists",
            _ => "items",
        };
        var text = string.Create(CultureInfo.InvariantCulture, $"{library.Items:N0} {noun}");
        return library.Episodes > 0 ? text + string.Create(CultureInfo.InvariantCulture, $" · {library.Episodes:N0} episodes") : text;
    }

    private static string? When(DateTimeOffset? at, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (at is not { } instant)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var day = DateOnly.FromDateTime(local.DateTime);
        var label = day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString("ddd d MMM", CultureInfo.InvariantCulture);
        return $"{label} {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>"42m", "1h 5m".</summary>
    internal static string Duration(long seconds)
    {
        var length = TimeSpan.FromSeconds(Math.Min(seconds, 10L * 365 * 24 * 3600));
        return length.TotalHours >= 1 ? $"{(int)length.TotalHours}h {length.Minutes}m" : $"{Math.Max(1, length.Minutes)}m";
    }
}
