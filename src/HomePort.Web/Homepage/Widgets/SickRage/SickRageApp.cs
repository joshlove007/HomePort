using System.Globalization;
using System.Text.Json;
using HomePort.Integrations;
using HomePort.Integrations.SickRage;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Upcoming;

namespace HomePort.Web.Homepage.Widgets.SickRage;

/// <summary>
/// SickRage / SickChill as a calendar source (docs/spec/homepage.md, row 13): the episodes its <c>future</c> command
/// lists (missed, today, soon and later), each on its air day. SickChill gives the air time in the show's own network
/// time zone as words, so events are whole days.
/// </summary>
internal sealed class SickRageApp : KeyedCalendarApp
{
    public static readonly SickRageApp Instance = new();

    private static readonly string[] Groups = ["missed", "today", "soon", "later"];

    public override string Id => "sickrage";

    public override string Name => "SickRage";

    public override string UrlKey => "sickrageURL";

    public override string TokenKey => "sickrageToken";

    public override string Items => "episodes";

    public override string Placeholder => "http://sickchill.lan:8081";

    public override string KeyHelp => "SickChill shows it under Settings, General, Interface (API key).";

    public override bool IsUsableKey(string? key) => SickRageClient.IsUsableKey(key);

    public override Task<JsonAnswer> ReadCalendarAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken) =>
        clients.Create<SickRageClient>(Id, server).GetFutureAsync(key, cancellationToken);

    public override async Task<JsonAnswer> TestAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken)
    {
        var answer = await clients.Create<SickRageClient>(Id, server).PingAsync(key, cancellationToken);
        return answer.Body is { } body && Succeeded(body) ? answer : answer with { Body = null };
    }

    internal override IEnumerable<CalendarEvent> Events(int server, JsonElement body)
    {
        if (!Succeeded(body) || ArrJson.Object(body, "data") is not { } data)
        {
            throw new JsonException("Not a future episode list.");
        }

        foreach (var group in Groups)
        {
            if (!data.TryGetProperty(group, out var episodes) || episodes.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var episode in episodes.EnumerateArray())
            {
                if (ArrJson.Date(episode, "airdate") is not { } day || ArrJson.Whole(episode, "season") is not { } season ||
                    ArrJson.Whole(episode, "episode") is not { } number)
                {
                    continue;
                }

                var show = ArrJson.Text(episode, "show_name") ?? "Unknown show";
                var showId = ArrJson.Whole(episode, "indexerid") ?? ArrJson.Whole(episode, "tvdbid") ?? 0;
                var code = string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{number:00}");
                var subtitle = ArrJson.Text(episode, "ep_name") is { } name ? $"{code} · {name}" : code;
                yield return new CalendarEvent(Id, "episode", string.Create(CultureInfo.InvariantCulture, $"{Id}-{server}-{showId}-{season}x{number}"),
                    show, subtitle, CalendarEvent.DateText(day), true, false, true, null);
            }
        }
    }

    private static bool Succeeded(JsonElement body) => body.ValueKind == JsonValueKind.Object && ArrJson.Text(body, "result") == "success";
}
