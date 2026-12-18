using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Sabnzbd;

/// <summary>
/// SABnzbd's API, from its public documentation: <c>GET /api?mode=queue|history|pause|resume&amp;output=json&amp;apikey=</c>.
/// A missing or wrong API key is answered with <c>{"status": false, "error": "API Key Incorrect"}</c> (or "Required").
/// The key has to go in the query string; the client's logging redacts query strings and HomePort never logs
/// exception text. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class SabnzbdClient(HttpClient http)
{
    /// <summary>How many finished jobs the card and the compat route show.</summary>
    public const int HistoryLimit = 10;

    /// <summary>The queue slot fields passed on (not <c>password</c>, <c>script</c> or anything else SABnzbd adds).</summary>
    public static readonly IReadOnlyList<string> QueueFields =
        ["nzo_id", "index", "filename", "status", "percentage", "mb", "mbleft", "size", "sizeleft", "timeleft", "cat", "priority", "labels", "avg_age", "time_added"];

    /// <summary>The history slot fields passed on (not <c>storage</c>, <c>path</c>, <c>url</c>, <c>password</c>, logs...).</summary>
    public static readonly IReadOnlyList<string> HistoryFields =
        ["nzo_id", "name", "status", "category", "bytes", "size", "completed", "download_time", "time_added"];

    /// <summary>The queue, the latest <see cref="HistoryLimit"/> finished jobs (null when that call failed) and the speed.</summary>
    public async Task<DownloaderSnapshot> LoadAsync(string apiKey, CancellationToken cancellationToken)
    {
        var (refused, answer) = await CallAsync("queue", apiKey, cancellationToken);
        if (refused)
        {
            return DownloaderSnapshot.Refused;
        }

        if (answer?["queue"] is not JsonObject queue || queue["slots"] is not JsonArray slots)
        {
            return DownloaderSnapshot.Failed;
        }

        var (_, history) = await CallAsync("history", apiKey, cancellationToken, $"&start=0&limit={HistoryLimit}");
        var finished = history?["history"] is JsonObject { } found && found["slots"] is JsonArray historySlots
            ? historySlots.OfType<JsonObject>().Select(HistoryItem).ToList()
            : null;
        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            [.. slots.OfType<JsonObject>().Select(QueueItem)],
            finished,
            DownloadSpeed: DownloaderHttp.Clamp(DownloaderHttp.Number(queue, "kbpersec") * 1024),
            Paused: DownloaderHttp.Flag(queue, "paused"));
    }

    /// <summary>Pauses or resumes the whole queue (<c>mode=pause</c> / <c>mode=resume</c>).</summary>
    public async Task<DownloaderOutcome> SetPausedAsync(bool pause, string apiKey, CancellationToken cancellationToken)
    {
        var (refused, answer) = await CallAsync(pause ? "pause" : "resume", apiKey, cancellationToken);
        return refused ? DownloaderOutcome.Refused
            : answer is JsonObject json && DownloaderHttp.Flag(json, "status") ? DownloaderOutcome.Ok
            : DownloaderOutcome.Failed;
    }

    /// <summary>One API call: whether SABnzbd refused the key, and the JSON it answered with (null when it wasn't JSON).</summary>
    private async Task<(bool Refused, JsonNode? Answer)> CallAsync(string mode, string apiKey, CancellationToken cancellationToken, string extra = "")
    {
        var path = $"api?mode={mode}&output=json{extra}&apikey={Uri.EscapeDataString(apiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (true, null);
        }

        if (!response.IsSuccessStatusCode)
        {
            return (false, null);
        }

        var answer = await DownloaderHttp.ReadJsonAsync(response, cancellationToken);
        var refused = answer is JsonObject json && json["status"] is JsonValue status && status.TryGetValue<bool>(out var ok) && !ok &&
                      DownloaderHttp.Text(json, "error").Contains("API Key", StringComparison.OrdinalIgnoreCase);
        return (refused, answer);
    }

    internal static DownloadItem QueueItem(JsonObject slot)
    {
        var status = DownloaderHttp.Text(slot, "status");
        var kind = KindOf(status);
        var eta = Seconds(DownloaderHttp.Text(slot, "timeleft"));
        var category = DownloaderHttp.Text(slot, "cat");
        return new DownloadItem(
            DownloaderHttp.Pick(slot, QueueFields),
            DownloaderHttp.Text(slot, "filename"),
            kind,
            status switch { "" => "Unknown", "Propagating" => "Delayed", _ => status },
            Math.Clamp(DownloaderHttp.Number(slot, "percentage") / 100, 0, 1),
            DownloadSpeed: 0,
            UploadSpeed: 0,
            EtaSeconds: kind == DownloadKind.Downloading && eta > 0 ? eta : null,
            Size: DownloaderHttp.Clamp(DownloaderHttp.Number(slot, "mb") * 1024 * 1024),
            Ratio: null,
            Category: category is "*" or "None" ? string.Empty : category);
    }

    internal static DownloadHistoryItem HistoryItem(JsonObject slot)
    {
        var status = DownloaderHttp.Text(slot, "status");
        var category = DownloaderHttp.Text(slot, "category");
        return new DownloadHistoryItem(
            DownloaderHttp.Pick(slot, HistoryFields),
            DownloaderHttp.Text(slot, "name"),
            status.Length == 0 ? "Unknown" : status,
            status == "Failed",
            DownloaderHttp.Count(slot, "bytes"),
            DownloaderHttp.UnixTime(slot, "completed"),
            category is "*" or "None" ? string.Empty : category);
    }

    internal static DownloadKind KindOf(string status) => status switch
    {
        "Downloading" or "Fetching" or "Grabbing" => DownloadKind.Downloading,
        "Paused" => DownloadKind.Paused,
        "Queued" or "Propagating" => DownloadKind.Queued,
        "Checking" or "QuickCheck" or "Verifying" or "Repairing" or "Extracting" or "Moving" or "Running" => DownloadKind.Checking,
        "Failed" => DownloadKind.Error,
        _ => DownloadKind.Other,
    };

    /// <summary>SABnzbd's time left, <c>H:MM:SS</c> or <c>D:HH:MM:SS</c>, in seconds; 0 when it isn't one.</summary>
    internal static long Seconds(string text)
    {
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 4)
        {
            return 0;
        }

        long[] units = [1, 60, 3600, 86400];
        var total = 0L;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[parts.Length - 1 - i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 1_000_000)
            {
                return 0;
            }

            total += value * units[i];
        }

        return total;
    }
}
