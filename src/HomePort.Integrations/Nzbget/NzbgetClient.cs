using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Nzbget;

/// <summary>
/// NZBGet's JSON-RPC API, from its public documentation: <c>POST /jsonrpc</c> with <c>listgroups</c> (the queue),
/// <c>history</c> and <c>status</c> (speed, paused), authenticated with HTTP basic authentication (the control or the
/// restricted user). Wrong credentials get HTTP 401. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class NzbgetClient(HttpClient http)
{
    public const int HistoryLimit = 10;

    /// <summary>The group fields passed on (not <c>DestDir</c>, <c>URL</c>, <c>Parameters</c> with unpack passwords, logs...).</summary>
    public static readonly IReadOnlyList<string> QueueFields =
    [
        "NZBID", "NZBName", "Kind", "Status", "Category", "FileSizeMB", "FileSizeLo", "FileSizeHi", "RemainingSizeMB", "RemainingSizeLo",
        "RemainingSizeHi", "DownloadedSizeMB", "PausedSizeMB", "MaxPriority", "ActiveDownloads", "Health", "CriticalHealth", "DownloadTimeSec",
        "PostStageProgress",
    ];

    /// <summary>The history fields passed on.</summary>
    public static readonly IReadOnlyList<string> HistoryFields =
        ["NZBID", "Name", "Kind", "Status", "Category", "FileSizeMB", "FileSizeLo", "FileSizeHi", "HistoryTime", "DownloadTimeSec"];

    private const long MiB = 1024 * 1024;

    public async Task<DownloaderSnapshot> LoadAsync(string? username, string? password, CancellationToken cancellationToken)
    {
        var auth = DownloaderHttp.Basic(username, password);
        var (refused, groups) = await CallAsync("listgroups", [0], auth, cancellationToken);
        if (refused)
        {
            return DownloaderSnapshot.Refused;
        }

        if (groups is not JsonArray queue)
        {
            return DownloaderSnapshot.Failed;
        }

        var (_, status) = await CallAsync("status", [], auth, cancellationToken);
        var (_, history) = await CallAsync("history", [false], auth, cancellationToken);
        var state = status as JsonObject;
        long? rate = state is null ? null : Wide(state, "DownloadRateLo", "DownloadRateHi") ?? DownloaderHttp.Count(state, "DownloadRate");
        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            [.. queue.OfType<JsonObject>().Select(group => QueueItem(group, rate ?? 0))],
            history is JsonArray done ? [.. done.OfType<JsonObject>().Take(HistoryLimit).Select(HistoryItem)] : null,
            DownloadSpeed: rate,
            Paused: state is null ? null : DownloaderHttp.Flag(state, "DownloadPaused"));
    }

    /// <summary>One call: whether NZBGet refused the credentials, and the call's <c>result</c> (null on any error).</summary>
    private async Task<(bool Refused, JsonNode? Result)> CallAsync(string method, JsonArray parameters, AuthenticationHeaderValue? auth, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("jsonrpc", UriKind.Relative))
        {
            Content = DownloaderHttp.Json(new JsonObject { ["version"] = "1.1", ["method"] = method, ["params"] = parameters, ["id"] = 1 }),
        };
        request.Headers.Authorization = auth;
        using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (true, null);
        }

        if (!response.IsSuccessStatusCode || await DownloaderHttp.ReadJsonAsync(response, cancellationToken) is not JsonObject answer || answer["error"] is JsonObject)
        {
            return (false, null);
        }

        return (false, answer["result"]);
    }

    internal static DownloadItem QueueItem(JsonObject group, long rate)
    {
        var status = DownloaderHttp.Text(group, "Status");
        var kind = KindOf(status);
        var size = Wide(group, "FileSizeLo", "FileSizeHi") ?? DownloaderHttp.Clamp(DownloaderHttp.Number(group, "FileSizeMB") * MiB);
        var remaining = Wide(group, "RemainingSizeLo", "RemainingSizeHi") ?? DownloaderHttp.Clamp(DownloaderHttp.Number(group, "RemainingSizeMB") * MiB);
        return new DownloadItem(
            DownloaderHttp.Pick(group, QueueFields),
            DownloaderHttp.Text(group, "NZBName"),
            kind,
            Label(status),
            size > 0 ? Math.Clamp((double)(size - Math.Min(remaining, size)) / size, 0, 1) : kind == DownloadKind.Done ? 1 : 0,
            DownloadSpeed: 0,
            UploadSpeed: 0,
            EtaSeconds: kind == DownloadKind.Downloading && rate > 0 && remaining > 0 ? remaining / rate : null,
            Size: size,
            Ratio: null,
            Category: DownloaderHttp.Text(group, "Category"));
    }

    internal static DownloadHistoryItem HistoryItem(JsonObject item)
    {
        // "SUCCESS/ALL", "FAILURE/PAR", "WARNING/SCRIPT", "DELETED/MANUAL": the part before the slash says how it ended.
        var status = DownloaderHttp.Text(item, "Status");
        var outcome = status.Split('/', 2)[0];
        return new DownloadHistoryItem(
            DownloaderHttp.Pick(item, HistoryFields),
            DownloaderHttp.Text(item, "Name"),
            outcome.Length == 0 ? "Unknown" : outcome[..1] + outcome[1..].ToLowerInvariant(),
            outcome == "FAILURE",
            Wide(item, "FileSizeLo", "FileSizeHi") ?? DownloaderHttp.Clamp(DownloaderHttp.Number(item, "FileSizeMB") * MiB),
            DownloaderHttp.UnixTime(item, "HistoryTime"),
            DownloaderHttp.Text(item, "Category"));
    }

    internal static DownloadKind KindOf(string status) => status switch
    {
        "DOWNLOADING" or "FETCHING" => DownloadKind.Downloading,
        "QUEUED" => DownloadKind.Queued,
        "PAUSED" => DownloadKind.Paused,
        "PP_FINISHED" => DownloadKind.Done,
        "PP_QUEUED" or "LOADING_PARS" or "VERIFYING_SOURCES" or "REPAIRING" or "VERIFYING_REPAIRED" or "RENAMING" or "UNPACKING" or "MOVING"
            or "POST_UNPACK_RENAMING" or "POST_DOWNLOAD_RENAMING" or "EXECUTING_SCRIPT" => DownloadKind.Checking,
        _ => DownloadKind.Other,
    };

    internal static string Label(string status) => status switch
    {
        "DOWNLOADING" => "Downloading",
        "FETCHING" => "Fetching NZB",
        "QUEUED" => "Queued",
        "PAUSED" => "Paused",
        "PP_QUEUED" => "Queued for post-processing",
        "LOADING_PARS" or "VERIFYING_SOURCES" or "VERIFYING_REPAIRED" => "Verifying",
        "REPAIRING" => "Repairing",
        "RENAMING" or "POST_UNPACK_RENAMING" or "POST_DOWNLOAD_RENAMING" => "Renaming",
        "UNPACKING" => "Unpacking",
        "MOVING" => "Moving",
        "EXECUTING_SCRIPT" => "Running script",
        "PP_FINISHED" => "Finished",
        _ => "Unknown",
    };

    /// <summary>NZBGet's 64-bit numbers come as two unsigned 32-bit halves; null when the low half is missing.</summary>
    internal static long? Wide(JsonObject json, string low, string high)
    {
        if (json[low] is not JsonValue)
        {
            return null;
        }

        var lo = Math.Min(DownloaderHttp.Count(json, low), uint.MaxValue);
        var hi = DownloaderHttp.Count(json, high);
        return hi > int.MaxValue ? long.MaxValue : (hi << 32) | lo;
    }
}
