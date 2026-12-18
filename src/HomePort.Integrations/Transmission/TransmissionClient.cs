using System.Net;
using System.Text.Json.Nodes;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Transmission;

/// <summary>
/// Transmission's RPC, from its public specification: <c>POST &lt;rpc-url&gt;rpc</c> (by default
/// <c>/transmission/rpc</c>) with <c>{"method": "torrent-get", "arguments": {"fields": [...]}}</c>, HTTP basic
/// authentication when the RPC asks for it, and the CSRF handshake: a request without a current
/// <c>X-Transmission-Session-Id</c> is answered 409 with the id to send instead. The id is remembered in
/// <see cref="DownloaderSessions"/>. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class TransmissionClient(HttpClient http)
{
    public const string App = "transmission";

    public const string SessionHeader = "X-Transmission-Session-Id";

    private const int MaxSessionIdLength = 200;

    /// <summary>The torrent fields asked for and passed on (no trackers, peers, files, paths or error text).</summary>
    public static readonly IReadOnlyList<string> Fields =
    [
        "id", "name", "status", "error", "percentDone", "rateDownload", "rateUpload", "eta", "sizeWhenDone", "totalSize", "uploadRatio",
        "isFinished", "labels", "addedDate", "doneDate", "queuePosition",
    ];

    /// <summary>
    /// The torrent list. With the default RPC folder the URL is just Transmission's address; a URL with a path (a reverse
    /// proxy, a custom <c>rpc-url</c>) names the RPC folder, and one ending in <c>/rpc</c> is the RPC endpoint itself.
    /// </summary>
    public Task<DownloaderSnapshot> LoadAsync(DownloaderSessions sessions, string key, string? username, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return sessions.CheckedAsync(App, key, () => GetTorrentsAsync(sessions, key, username, password, cancellationToken), cancellationToken);
    }

    /// <summary>One <c>torrent-get</c>, with the handshake when the session id is missing or stale. Remembers the id that worked.</summary>
    private async Task<DownloaderSnapshot> GetTorrentsAsync(DownloaderSessions sessions, string key, string? username, string? password, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["method"] = "torrent-get", ["arguments"] = new JsonObject { ["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode)f)]) } };
        var sessionId = sessions.Session(App, key);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RpcPath()) { Content = DownloaderHttp.Json(body) };
            request.Headers.Authorization = DownloaderHttp.Basic(username, password);
            if (sessionId is not null)
            {
                request.Headers.TryAddWithoutValidation(SessionHeader, sessionId);
            }

            using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Conflict && attempt == 0 && SessionId(response) is { } fresh)
            {
                sessionId = fresh;
                continue;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return DownloaderSnapshot.Refused;
            }

            if (!response.IsSuccessStatusCode ||
                await DownloaderHttp.ReadJsonAsync(response, cancellationToken) is not JsonObject answer ||
                DownloaderHttp.Text(answer, "result") != "success" ||
                answer["arguments"] is not JsonObject arguments || arguments["torrents"] is not JsonArray torrents)
            {
                return DownloaderSnapshot.Failed;
            }

            if (sessionId is not null)
            {
                sessions.Remember(App, key, sessionId);
            }

            var items = torrents.OfType<JsonObject>().Select(Item).ToList();
            return new DownloaderSnapshot(
                DownloaderOutcome.Ok,
                items,
                DownloadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.DownloadSpeed)),
                UploadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.UploadSpeed)));
        }

        return DownloaderSnapshot.Failed;
    }

    private Uri RpcPath()
    {
        var path = http.BaseAddress?.AbsolutePath ?? "/";
        return new Uri(path == "/" ? "transmission/rpc" : path.EndsWith("/rpc/", StringComparison.Ordinal) ? "../rpc" : "rpc", UriKind.Relative);
    }

    private static string? SessionId(HttpResponseMessage response) =>
        response.Headers.TryGetValues(SessionHeader, out var values) && values.FirstOrDefault() is { Length: > 0 and <= MaxSessionIdLength } id &&
        id.All(c => c is > ' ' and < (char)127)
            ? id
            : null;

    internal static DownloadItem Item(JsonObject torrent)
    {
        var status = (int)Math.Min(DownloaderHttp.Number(torrent, "status"), 100);
        var progress = Math.Clamp(DownloaderHttp.Number(torrent, "percentDone"), 0, 1);
        var finished = progress >= 1 || DownloaderHttp.Flag(torrent, "isFinished");
        var (kind, state) = DownloaderHttp.Number(torrent, "error") != 0 ? (DownloadKind.Error, "Error") : status switch
        {
            0 when finished => (DownloadKind.Done, "Completed"),
            0 => (DownloadKind.Paused, "Stopped"),
            1 => (DownloadKind.Checking, "Queued to check"),
            2 => (DownloadKind.Checking, "Checking"),
            3 => (DownloadKind.Queued, "Queued"),
            4 => (DownloadKind.Downloading, "Downloading"),
            5 => (DownloadKind.Seeding, "Queued to seed"),
            6 => (DownloadKind.Seeding, "Seeding"),
            _ => (DownloadKind.Other, "Unknown"),
        };
        var eta = DownloaderHttp.Number(torrent, "eta");
        var ratio = DownloaderHttp.Number(torrent, "uploadRatio");
        var size = DownloaderHttp.Count(torrent, "sizeWhenDone");
        var labels = torrent["labels"] is JsonArray list
            ? string.Join(", ", list.OfType<JsonValue>().Select(label => label.TryGetValue<string>(out var text) ? text : null).OfType<string>())
            : string.Empty;
        return new DownloadItem(
            DownloaderHttp.Pick(torrent, Fields),
            DownloaderHttp.Text(torrent, "name"),
            kind,
            state,
            progress,
            DownloaderHttp.Count(torrent, "rateDownload"),
            DownloaderHttp.Count(torrent, "rateUpload"),
            EtaSeconds: kind == DownloadKind.Downloading && eta > 0 ? DownloaderHttp.Clamp(eta) : null,
            Size: size > 0 ? size : DownloaderHttp.Count(torrent, "totalSize"),
            Ratio: ratio >= 0 ? ratio : null,
            Category: labels);
    }
}
