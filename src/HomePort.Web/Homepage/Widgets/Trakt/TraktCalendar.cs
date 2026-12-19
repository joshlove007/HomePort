using System.Globalization;
using System.Text.Json;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>Turns Trakt's calendar answers into <see cref="CalendarEvent"/>s, from the documented fields.</summary>
internal static class TraktCalendar
{
    public const string Source = "trakt";

    /// <summary>
    /// <c>calendars/my/shows</c>: <c>[{"first_aired": "...Z", "episode": {"season", "number", "title", "ids"}, "show": {"title", "year", "ids"}}]</c>.
    /// Throws <see cref="JsonException"/> when it isn't a list.
    /// </summary>
    public static IEnumerable<CalendarEvent> Shows(JsonElement body)
    {
        foreach (var entry in List(body))
        {
            var episode = ArrJson.Object(entry, "episode");
            var show = ArrJson.Object(entry, "show");
            if (ArrJson.Instant(entry, "first_aired") is not { } aired || episode is null ||
                ArrJson.Whole(episode, "season") is not { } season || ArrJson.Whole(episode, "number") is not { } number)
            {
                continue;
            }

            var id = TraktId(episode) is { } episodeId
                ? $"e{episodeId}"
                : string.Create(CultureInfo.InvariantCulture, $"s{TraktId(show) ?? 0}-{season}x{number}");
            var code = string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{number:00}");
            var subtitle = ArrJson.Text(episode, "title") is { } title ? $"{code} · {title}" : code;
            yield return new CalendarEvent(Source, "episode", $"{Source}-0-{id}", ArrJson.Text(show, "title") ?? "Unknown show", subtitle,
                CalendarEvent.InstantText(aired), false, false, true, null);
        }
    }

    /// <summary><c>calendars/my/movies</c>: <c>[{"released": "2026-12-20", "movie": {"title", "year", "ids"}}]</c>.</summary>
    public static IEnumerable<CalendarEvent> Movies(JsonElement body)
    {
        foreach (var entry in List(body))
        {
            var movie = ArrJson.Object(entry, "movie");
            if (ArrJson.Date(entry, "released") is not { } day || movie is null)
            {
                continue;
            }

            var title = ArrJson.Text(movie, "title") ?? "Unknown movie";
            if (ArrJson.Whole(movie, "year") is { } year and > 0)
            {
                title += string.Create(CultureInfo.InvariantCulture, $" ({year})");
            }

            var id = TraktId(movie) is { } movieId ? $"m{movieId}" : $"m-{CalendarEvent.DateText(day)}-{title}";
            yield return new CalendarEvent(Source, "movie", $"{Source}-0-{id}", title, "Release", CalendarEvent.DateText(day), true, false, true, null);
        }
    }

    private static long? TraktId(JsonElement? item) => item is { } value ? ArrJson.Whole(ArrJson.Object(value, "ids"), "trakt") : null;

    private static JsonElement.ArrayEnumerator List(JsonElement body) =>
        body.ValueKind == JsonValueKind.Array ? body.EnumerateArray() : throw new JsonException("Not a calendar list.");
}
