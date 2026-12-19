using System.Globalization;
using System.Text.Json;
using HomePort.Integrations;
using HomePort.Integrations.CouchPotato;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Upcoming;

namespace HomePort.Web.Homepage.Widgets.CouchPotato;

/// <summary>
/// CouchPotato as a calendar source (docs/spec/homepage.md, row 12): its wanted movies, each on its cinema and its
/// disc release day (<c>info.release_date.theater</c> and <c>dvd</c>), like Radarr's release types.
/// </summary>
internal sealed class CouchPotatoApp : KeyedCalendarApp
{
    public static readonly CouchPotatoApp Instance = new();

    private static readonly (string Field, string Type, string Label)[] Releases =
    [
        ("theater", "cinema", "In cinemas"),
        ("dvd", "physical", "Physical release"),
    ];

    public override string Id => "couchpotato";

    public override string Name => "CouchPotato";

    public override string UrlKey => "couchpotatoURL";

    public override string TokenKey => "couchpotatoToken";

    public override string Items => "movies";

    public override string Placeholder => "http://couchpotato.lan:5050";

    public override string KeyHelp => "CouchPotato shows it under Settings, General (advanced settings).";

    public override bool IsUsableKey(string? key) => CouchPotatoClient.IsUsableKey(key);

    public override Task<JsonAnswer> ReadCalendarAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken) =>
        clients.Create<CouchPotatoClient>(Id, server).GetWantedAsync(key, cancellationToken);

    public override async Task<JsonAnswer> TestAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken)
    {
        var answer = await clients.Create<CouchPotatoClient>(Id, server).GetAvailableAsync(key, cancellationToken);
        // Only CouchPotato's own answer counts: another app at the URL may answer 200 too.
        return answer.Body is { ValueKind: JsonValueKind.Object } body && ArrJson.Flag(body, "success") ? answer : answer with { Body = null };
    }

    internal override IEnumerable<CalendarEvent> Events(int server, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("movies", out var movies) || movies.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Not a movie list.");
        }

        foreach (var movie in movies.EnumerateArray())
        {
            if (ArrJson.Text(movie, "_id") is not { } id)
            {
                continue;
            }

            var info = ArrJson.Object(movie, "info");
            var title = ArrJson.Text(movie, "title") ?? FirstTitle(info) ?? "Unknown movie";
            if (ArrJson.Whole(info, "year") is { } year and > 0)
            {
                title += string.Create(CultureInfo.InvariantCulture, $" ({year})");
            }

            var dates = info is { } details ? ArrJson.Object(details, "release_date") : null;
            var downloaded = movie.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array &&
                releases.EnumerateArray().Any(release => ArrJson.Text(release, "status") is "done" or "downloaded");
            foreach (var (field, type, label) in Releases)
            {
                if (Day(dates, field) is { } day)
                {
                    yield return new CalendarEvent(Id, "movie", $"{Id}-{server}-{id}-{type}", title, label, CalendarEvent.DateText(day), true, downloaded, true, type);
                }
            }
        }
    }

    private static string? FirstTitle(JsonElement? info) =>
        info is { } details && details.TryGetProperty("titles", out var titles) && titles.ValueKind == JsonValueKind.Array &&
        titles.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first && first.GetString() is { Length: > 0 } text
            ? text.Length > ArrJson.MaxText ? text[..ArrJson.MaxText] : text
            : null;

    /// <summary>A release day: CouchPotato keeps them as Unix times (0 when unknown).</summary>
    private static DateOnly? Day(JsonElement? dates, string field) =>
        ArrJson.Number(dates, field) is { } seconds and > 0 and < 253_402_300_799
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds((long)seconds).UtcDateTime)
            : null;
}
