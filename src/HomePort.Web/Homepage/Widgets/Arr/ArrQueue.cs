using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Integrations.Arr;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// A download in an app's queue, with only what's safe and useful to show: no download ids (torrent hashes), output
/// paths or indexer details. <see cref="Status"/>, <see cref="TrackedDownloadStatus"/> and
/// <see cref="TrackedDownloadState"/> are the app's own values; sizes are bytes; <see cref="TimeLeft"/> is the app's
/// <c>hh:mm:ss</c> (or <c>d.hh:mm:ss</c>) text.
/// </summary>
internal sealed record ArrQueueItem(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string? Subtitle,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("trackedDownloadStatus")] string? TrackedDownloadStatus,
    [property: JsonPropertyName("trackedDownloadState")] string? TrackedDownloadState,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sizeLeft")] long SizeLeft,
    [property: JsonPropertyName("timeLeft")] string? TimeLeft,
    [property: JsonPropertyName("estimatedCompletionTime")] string? EstimatedCompletionTime,
    [property: JsonPropertyName("protocol")] string? Protocol,
    [property: JsonPropertyName("downloadClient")] string? DownloadClient);

/// <summary>Turns an app's <c>queue</c> answer (paged, or a plain list) into <see cref="ArrQueueItem"/>s.</summary>
internal static class ArrQueue
{
    /// <summary>The downloads in <paramref name="body"/> from server number <paramref name="server"/>. Throws when it isn't a list.</summary>
    public static IEnumerable<ArrQueueItem> Items(ArrApp app, int server, JsonElement body) =>
        ArrJson.Records(body)
            .Where(record => record.ValueKind == JsonValueKind.Object && ArrJson.Whole(record, "id") is not null)
            .Select(record => Item(app, server, record));

    private static ArrQueueItem Item(ArrApp app, int server, JsonElement record)
    {
        var release = ArrJson.Text(record, "title");
        var (title, subtitle) = app.Kind switch
        {
            ArrKind.Sonarr => (ArrJson.Text(ArrJson.Object(record, "series"), "title"), Episode(ArrJson.Object(record, "episode"))),
            ArrKind.Radarr => (ArrJson.Text(ArrJson.Object(record, "movie"), "title"), Year(ArrJson.Object(record, "movie"))),
            _ => (ArrJson.Text(ArrJson.Object(record, "artist"), "artistName"), ArrJson.Text(ArrJson.Object(record, "album"), "title")),
        };
        return new ArrQueueItem(
            app.Id,
            string.Create(CultureInfo.InvariantCulture, $"{app.Id}-{server}-{ArrJson.Whole(record, "id")}"),
            title ?? release ?? "Unknown",
            subtitle,
            ArrJson.Text(record, "status") ?? "unknown",
            ArrJson.Text(record, "trackedDownloadStatus"),
            ArrJson.Text(record, "trackedDownloadState"),
            ArrJson.Amount(record, "size"),
            ArrJson.Amount(record, "sizeleft"),
            ArrJson.Text(record, "timeleft"),
            ArrJson.Text(record, "estimatedCompletionTime"),
            ArrJson.Text(record, "protocol"),
            ArrJson.Text(record, "downloadClient"));
    }

    private static string? Episode(JsonElement? episode)
    {
        if (episode is null)
        {
            return null;
        }

        var code = ArrJson.Whole(episode, "seasonNumber") is { } season && ArrJson.Whole(episode, "episodeNumber") is { } number
            ? string.Create(CultureInfo.InvariantCulture, $"S{season:00}E{number:00}")
            : null;
        var text = string.Join(" · ", new[] { code, ArrJson.Text(episode, "title") }.OfType<string>());
        return text.Length > 0 ? text : null;
    }

    private static string? Year(JsonElement? movie) =>
        ArrJson.Whole(movie, "year") is { } year and > 0 ? year.ToString(CultureInfo.InvariantCulture) : null;
}
