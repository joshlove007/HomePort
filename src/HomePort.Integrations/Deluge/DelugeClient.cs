using System.Text.Json.Nodes;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.Deluge;

/// <summary>
/// Deluge's web UI JSON-RPC, from its public documentation: <c>POST /json</c> with <c>auth.login</c> (the web UI
/// password; the session is the <c>_session_id</c> cookie) and <c>web.update_ui</c> (the torrents with the fields asked
/// for, the transfer rates and whether the web UI is connected to a Deluge daemon). An expired session is answered with
/// error code 1, "Not authenticated". The cookie is remembered in <see cref="DownloaderSessions"/>. HomePort never
/// connects the web UI to a daemon itself. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed class DelugeClient(HttpClient http)
{
    public const string App = "deluge";

    private const string CookieName = "_session_id";

    private const int MaxCookieLength = 512;

    /// <summary>The torrent fields asked for and passed on (no trackers, peers, files or paths), plus the torrent's <c>hash</c>.</summary>
    public static readonly IReadOnlyList<string> Fields =
    [
        "name", "state", "progress", "download_payload_rate", "upload_payload_rate", "eta", "total_wanted", "total_size", "ratio", "label",
        "time_added", "queue",
    ];

    /// <summary>
    /// The torrents, with the remembered session when there is one. Signing in (when there's none, or it expired) goes
    /// through <see cref="DownloaderSessions.GuardAsync"/>, so concurrent card loads sign in once and a refused password
    /// is tried once per pause.
    /// </summary>
    public async Task<DownloaderSnapshot> LoadAsync(DownloaderSessions sessions, string key, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Session(App, key) is { } cookie)
        {
            var (expired, result) = await UpdateAsync(cookie, cancellationToken);
            if (!expired)
            {
                return Snapshot(result);
            }

            sessions.Forget(App, cookie);
        }

        return await sessions.GuardAsync(App, key, async () =>
        {
            // The call before this one may have signed in already.
            if (sessions.Session(App, key) is not { } session)
            {
                var (refused, fresh) = await LoginAsync(password ?? string.Empty, cancellationToken);
                if (refused)
                {
                    return DownloaderSnapshot.Refused;
                }

                if (fresh is null)
                {
                    return DownloaderSnapshot.Failed;
                }

                sessions.Remember(App, key, fresh);
                session = fresh;
            }

            var (expired, result) = await UpdateAsync(session, cancellationToken);
            return expired ? DownloaderSnapshot.Failed : Snapshot(result);
        }, cancellationToken);
    }

    private Task<(bool Expired, JsonNode? Result)> UpdateAsync(string cookie, CancellationToken cancellationToken) =>
        CallAsync("web.update_ui", [new JsonArray([.. Fields.Select(field => (JsonNode)field)]), new JsonObject()], cookie, cancellationToken);

    internal static DownloaderSnapshot Snapshot(JsonNode? result)
    {
        if (result is not JsonObject ui)
        {
            return DownloaderSnapshot.Failed;
        }

        if (ui["connected"] is JsonValue connected && connected.TryGetValue<bool>(out var isConnected) && !isConnected)
        {
            return DownloaderSnapshot.Disconnected;
        }

        if (ui["torrents"] is not JsonObject torrents)
        {
            return DownloaderSnapshot.Failed;
        }

        var items = torrents
            .Where(entry => entry.Value is JsonObject)
            .Select(entry => Item(entry.Key, (JsonObject)entry.Value!))
            .ToList();
        var stats = ui["stats"] as JsonObject;
        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            items,
            DownloadSpeed: stats?["download_rate"] is JsonValue ? DownloaderHttp.Count(stats, "download_rate") : DownloaderHttp.SaturatingSum(items.Select(i => i.DownloadSpeed)),
            UploadSpeed: stats?["upload_rate"] is JsonValue ? DownloaderHttp.Count(stats, "upload_rate") : DownloaderHttp.SaturatingSum(items.Select(i => i.UploadSpeed)));
    }

    /// <summary>Signs in: refused when Deluge answered <c>false</c>, else the session cookie (null when there was none).</summary>
    private async Task<(bool Refused, string? Cookie)> LoginAsync(string password, CancellationToken cancellationToken)
    {
        using var request = Request("auth.login", [password], cookie: null);
        using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
        if (!response.IsSuccessStatusCode || await DownloaderHttp.ReadJsonAsync(response, cancellationToken) is not JsonObject answer ||
            answer["result"] is not JsonValue result || !result.TryGetValue<bool>(out var ok))
        {
            return (false, null);
        }

        return ok ? (false, SessionCookie(response)) : (true, null);
    }

    /// <summary>One call with the session: whether Deluge said the session is gone, and the call's result (null on any error).</summary>
    private async Task<(bool Expired, JsonNode? Result)> CallAsync(string method, JsonArray parameters, string cookie, CancellationToken cancellationToken)
    {
        using var request = Request(method, parameters, cookie);
        using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
        if (!response.IsSuccessStatusCode || await DownloaderHttp.ReadJsonAsync(response, cancellationToken) is not JsonObject answer)
        {
            return (false, null);
        }

        if (answer["error"] is JsonObject error)
        {
            return (DownloaderHttp.Number(error, "code") == 1, null);
        }

        return (false, answer["result"]);
    }

    private static HttpRequestMessage Request(string method, JsonArray parameters, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("json", UriKind.Relative))
        {
            Content = DownloaderHttp.Json(new JsonObject { ["method"] = method, ["params"] = parameters, ["id"] = 1 }),
        };
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return request;
    }

    /// <summary>The <c>_session_id</c> cookie from a login response as <c>name=value</c>, or null.</summary>
    internal static string? SessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        foreach (var header in values)
        {
            var pair = header.Split(';', 2)[0].Trim();
            if (pair.StartsWith(CookieName + "=", StringComparison.Ordinal) && pair.Length > CookieName.Length + 1 && pair.Length <= MaxCookieLength &&
                pair.All(c => c is > ' ' and < (char)127 and not (';' or ',' or '"' or '\\')))
            {
                return pair;
            }
        }

        return null;
    }

    internal static DownloadItem Item(string hash, JsonObject torrent)
    {
        var state = DownloaderHttp.Text(torrent, "state");
        var progress = Math.Clamp(DownloaderHttp.Number(torrent, "progress") / 100, 0, 1);
        var finished = progress >= 1;
        var (kind, label) = state switch
        {
            "Downloading" => (DownloadKind.Downloading, "Downloading"),
            "Allocating" => (DownloadKind.Downloading, "Allocating"),
            "Seeding" => (DownloadKind.Seeding, "Seeding"),
            "Paused" when finished => (DownloadKind.Done, "Completed"),
            "Paused" => (DownloadKind.Paused, "Paused"),
            "Queued" when finished => (DownloadKind.Seeding, "Queued to seed"),
            "Queued" => (DownloadKind.Queued, "Queued"),
            "Checking" => (DownloadKind.Checking, "Checking"),
            "Moving" => (DownloadKind.Checking, "Moving"),
            "Error" => (DownloadKind.Error, "Error"),
            _ => (DownloadKind.Other, "Unknown"),
        };
        var upstream = DownloaderHttp.Pick(torrent, Fields);
        upstream["hash"] = hash;
        var eta = DownloaderHttp.Number(torrent, "eta");
        var ratio = DownloaderHttp.Number(torrent, "ratio");
        var size = DownloaderHttp.Count(torrent, "total_wanted");
        return new DownloadItem(
            upstream,
            DownloaderHttp.Text(torrent, "name"),
            kind,
            label,
            progress,
            DownloaderHttp.Count(torrent, "download_payload_rate"),
            DownloaderHttp.Count(torrent, "upload_payload_rate"),
            EtaSeconds: kind == DownloadKind.Downloading && eta > 0 ? DownloaderHttp.Clamp(eta) : null,
            Size: size > 0 ? size : DownloaderHttp.Count(torrent, "total_size"),
            Ratio: ratio >= 0 ? ratio : null,
            Category: DownloaderHttp.Text(torrent, "label"));
    }
}
