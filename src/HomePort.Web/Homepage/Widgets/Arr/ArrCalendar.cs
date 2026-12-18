using System.Globalization;
using System.Text.Json;
using HomePort.Integrations.Arr;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>Turns an app's <c>calendar</c> answer into <see cref="CalendarEvent"/>s, from the apps' documented fields.</summary>
internal static class ArrCalendar
{
    private static readonly (string Field, string Type, string Label)[] Releases =
    [
        ("inCinemas", "cinema", "In cinemas"),
        ("digitalRelease", "digital", "Digital release"),
        ("physicalRelease", "physical", "Physical release"),
    ];

    /// <summary>The events in <paramref name="body"/> (a JSON array) from server number <paramref name="server"/>. Throws when it isn't a list.</summary>
    public static IEnumerable<CalendarEvent> Events(ArrApp app, ArrSettings settings, int server, JsonElement body) =>
        ArrJson.Records(body).SelectMany(item => app.Kind switch
        {
            ArrKind.Sonarr => Episode(server, item),
            ArrKind.Radarr => Movie(server, item, settings),
            _ => Album(server, item),
        });

    private static IEnumerable<CalendarEvent> Episode(int server, JsonElement item)
    {
        var id = ArrJson.Whole(item, "id");
        var show = ArrJson.Text(ArrJson.Object(item, "series"), "title") ?? "Unknown series";
        var code = ArrJson.Whole(item, "seasonNumber") is { } season && ArrJson.Whole(item, "episodeNumber") is { } episode
            ? string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{episode:00}")
            : null;
        var subtitle = string.Join(" · ", new[] { code, ArrJson.Text(item, "title") }.OfType<string>());
        var (start, allDay) = ArrJson.Instant(item, "airDateUtc") is { } aired
            ? (CalendarEvent.InstantText(aired), false)
            : ArrJson.Date(item, "airDate") is { } day ? (CalendarEvent.DateText(day), true) : (null, false);
        if (id is null || start is null)
        {
            yield break;
        }

        yield return new CalendarEvent("sonarr", "episode", $"sonarr-{server}-{id}", show, subtitle.Length > 0 ? subtitle : null, start, allDay,
            ArrJson.Flag(item, "hasFile"), ArrJson.Flag(item, "monitored"), null);
    }

    private static IEnumerable<CalendarEvent> Movie(int server, JsonElement item, ArrSettings settings)
    {
        if (ArrJson.Whole(item, "id") is not { } id)
        {
            yield break;
        }

        var title = ArrJson.Text(item, "title") ?? "Unknown movie";
        if (ArrJson.Whole(item, "year") is { } year and > 0)
        {
            title += string.Create(CultureInfo.InvariantCulture, $" ({year})");
        }

        foreach (var (field, type, label) in Releases)
        {
            var wanted = type switch { "cinema" => settings.CinemaRelease, "digital" => settings.DigitalRelease, _ => settings.PhysicalRelease };
            if (wanted && ArrJson.Date(item, field) is { } day)
            {
                yield return new CalendarEvent("radarr", "movie", $"radarr-{server}-{id}-{type}", title, label, CalendarEvent.DateText(day), true,
                    ArrJson.Flag(item, "hasFile"), ArrJson.Flag(item, "monitored"), type);
            }
        }
    }

    private static IEnumerable<CalendarEvent> Album(int server, JsonElement item)
    {
        if (ArrJson.Whole(item, "id") is not { } id || ArrJson.Date(item, "releaseDate") is not { } day)
        {
            yield break;
        }

        var artist = ArrJson.Text(ArrJson.Object(item, "artist"), "artistName") ?? "Unknown artist";
        var complete = ArrJson.Number(ArrJson.Object(item, "statistics"), "percentOfTracks") >= 100;
        yield return new CalendarEvent("lidarr", "album", $"lidarr-{server}-{id}", artist, ArrJson.Text(item, "title"), CalendarEvent.DateText(day), true,
            complete, ArrJson.Flag(item, "monitored"), null);
    }
}
