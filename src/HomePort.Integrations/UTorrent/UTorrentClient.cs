using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.UTorrent;

/// <summary>
/// uTorrent's WebUI API, from its public documentation: HTTP basic authentication on every call; <c>GET
/// /gui/token.html</c> gives a token (in <c>&lt;div id='token'&gt;</c>) and the <c>GUID</c> cookie it belongs to;
/// <c>GET /gui/?token=..&amp;list=1</c> with both lists the torrents, each an array of fields in a fixed order. A stale
/// token is answered 400 (some builds 401), so the token is fetched again once. The token and cookie are remembered in
/// <see cref="DownloaderSessions"/>. Make one per call with <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public sealed partial class UTorrentClient(HttpClient http)
{
    public const string App = "utorrent";

    private const string CookieName = "GUID";

    private const int MaxCookieLength = 512;

    private const int MaxText = 1000;

    private const int MaxTokenPage = 64 * 1024;

    /// <summary>
    /// The array positions passed on, under the names the Organizr-compatible route uses (<c>Hash</c>,
    /// <c>TorrentStatus</c>, <c>Name</c>, <c>Progress</c> in thousandths, <c>upSpeed</c>, <c>Labels</c>, <c>Message</c>,
    /// ...). Not the download and RSS feed URLs (which can carry passkeys), the save path or the stream id.
    /// </summary>
    public static readonly IReadOnlyList<(int Index, string Field)> Columns =
    [
        (0, "Hash"), (1, "TorrentStatus"), (2, "Name"), (3, "Size"), (4, "Progress"), (5, "Downloaded"), (6, "Uploaded"), (7, "Ratio"),
        (8, "upSpeed"), (9, "downSpeed"), (10, "eta"), (11, "Labels"), (12, "PeersConnected"), (13, "PeersInSwarm"),
        (14, "SeedsConnected"), (15, "SeedsInSwarm"), (16, "Availability"), (17, "TorrentQueueOrder"), (18, "Remaining"),
        (21, "Message"), (23, "DateAdded"), (24, "DateCompleted"),
    ];

    [Flags]
    private enum Status
    {
        Started = 1,
        Checking = 2,
        Error = 16,
        Paused = 32,
        Queued = 64,
    }

    /// <summary>
    /// The torrents. uTorrent checks the credentials on every call, so every call goes through
    /// <see cref="DownloaderSessions.CheckedAsync"/>: with the remembered token when there is one, and once more with a
    /// fresh token when uTorrent says that one is stale.
    /// </summary>
    public Task<DownloaderSnapshot> LoadAsync(DownloaderSessions sessions, string key, string? username, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var auth = DownloaderHttp.Basic(username, password);
        return sessions.CheckedAsync(App, key, async token =>
        {
            // One retry per load: a remembered token uTorrent turns down already used it.
            var retried = false;
            if (sessions.Session(App, key) is { } session)
            {
                var (status, result) = await ListAsync(session, auth, token);
                if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
                {
                    return result;
                }

                sessions.Forget(App, session);
                retried = true;
            }

            // Without a remembered token a fresh one can still be turned down once (it raced a restart, or the build
            // answers a new session's first list with 401), so a second fresh token gets a try; only its answer decides.
            while (true)
            {
                var (refused, fresh) = await TokenAsync(auth, token);
                if (refused)
                {
                    return DownloaderSnapshot.Refused;
                }

                if (fresh is null)
                {
                    return DownloaderSnapshot.Failed;
                }

                var (status, snapshot) = await ListAsync(fresh, auth, token);
                if (!retried && status is (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
                {
                    retried = true;
                    continue;
                }

                if (snapshot.Outcome == DownloaderOutcome.Ok)
                {
                    sessions.Remember(App, key, fresh);
                }

                return snapshot;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// A new token and its cookie as one session (<c>token\ncookie</c>); refused when uTorrent turned the credentials
    /// down. The status decides before any of the body is read; a page is read within <see cref="MaxTokenPage"/> and the
    /// client's timeout.
    /// </summary>
    private async Task<(bool Refused, string? Session)> TokenAsync(AuthenticationHeaderValue? auth, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path("token.html"));
        request.Headers.Authorization = auth;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (true, null);
        }

        if (!response.IsSuccessStatusCode || await CappedResponse.ReadBodyAsync(response, MaxTokenPage, timeout.Token) is not { } page)
        {
            return (false, null);
        }

        return Token(Encoding.UTF8.GetString(page)) is { } fresh ? (false, fresh + "\n" + (SessionCookie(response) ?? string.Empty)) : (false, null);
    }

    /// <summary>The token in token.html, or null.</summary>
    private static string? Token(string html)
    {
        try
        {
            return TokenPattern().Match(html) is { Success: true } match ? match.Groups["token"].Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The list with a session: the status uTorrent answered and what it means (refused, failed or the torrents).</summary>
    private async Task<(HttpStatusCode Status, DownloaderSnapshot Snapshot)> ListAsync(string session, AuthenticationHeaderValue? auth, CancellationToken cancellationToken)
    {
        var parts = session.Split('\n', 2);
        using var request = new HttpRequestMessage(HttpMethod.Get, Path($"?token={Uri.EscapeDataString(parts[0])}&list=1"));
        request.Headers.Authorization = auth;
        if (parts.Length == 2 && parts[1].Length > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", parts[1]);
        }

        using var response = await DownloaderHttp.SendAsync(http, request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (response.StatusCode, DownloaderSnapshot.Refused);
        }

        if (!response.IsSuccessStatusCode ||
            await DownloaderHttp.ReadJsonAsync(response, cancellationToken) is not JsonObject answer || answer["torrents"] is not JsonArray torrents)
        {
            return (response.StatusCode, DownloaderSnapshot.Failed);
        }

        var items = torrents.OfType<JsonArray>().Select(Item).ToList();
        return (response.StatusCode, new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            items,
            DownloadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.DownloadSpeed)),
            UploadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.UploadSpeed))));
    }

    /// <summary>A WebUI path: under <c>gui/</c>, unless the URL already ends in <c>/gui</c>.</summary>
    private Uri Path(string path)
    {
        var inGui = http.BaseAddress?.AbsolutePath.EndsWith("/gui/", StringComparison.OrdinalIgnoreCase) == true;
        return new Uri((inGui ? string.Empty : "gui/") + path, UriKind.Relative);
    }

    /// <summary>The <c>GUID</c> cookie from the token response as <c>name=value</c>, or null.</summary>
    private static string? SessionCookie(HttpResponseMessage response)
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

    internal static DownloadItem Item(JsonArray row)
    {
        var torrent = new JsonObject();
        foreach (var (index, field) in Columns)
        {
            torrent[field] = index < row.Count && row[index] is JsonValue value ? Copy(value) : null;
        }

        var status = (Status)(int)Math.Clamp(DownloaderHttp.Number(torrent, "TorrentStatus"), 0, int.MaxValue);
        var progress = Math.Clamp(DownloaderHttp.Number(torrent, "Progress") / 1000, 0, 1);
        var finished = progress >= 1;
        var (kind, state) =
            status.HasFlag(Status.Error) ? (DownloadKind.Error, "Error")
            : status.HasFlag(Status.Checking) ? (DownloadKind.Checking, "Checking")
            : status.HasFlag(Status.Started) && status.HasFlag(Status.Paused) ? finished ? (DownloadKind.Done, "Completed") : (DownloadKind.Paused, "Paused")
            : status.HasFlag(Status.Started) ? finished ? (DownloadKind.Seeding, "Seeding") : (DownloadKind.Downloading, "Downloading")
            : status.HasFlag(Status.Queued) ? finished ? (DownloadKind.Seeding, "Queued to seed") : (DownloadKind.Queued, "Queued")
            : finished ? (DownloadKind.Done, "Finished")
            : (DownloadKind.Paused, "Stopped");

        // uTorrent's message is "Downloading 45.2 %" or "Seeding": Status is its words, Percent the progress.
        var message = DownloaderHttp.Text(torrent, "Message").Trim();
        if (message.EndsWith('%'))
        {
            message = message[..^1].TrimEnd().TrimEnd("0123456789.,".ToCharArray()).TrimEnd();
        }

        torrent["Status"] = message.Length > 0 ? message : state;
        torrent["Percent"] = (progress * 100).ToString("0.0", CultureInfo.InvariantCulture) + " %";
        var eta = DownloaderHttp.Number(torrent, "eta");
        return new DownloadItem(
            torrent,
            DownloaderHttp.Text(torrent, "Name"),
            kind,
            state,
            progress,
            DownloaderHttp.Count(torrent, "downSpeed"),
            DownloaderHttp.Count(torrent, "upSpeed"),
            EtaSeconds: kind == DownloadKind.Downloading && eta > 0 ? DownloaderHttp.Clamp(eta) : null,
            Size: DownloaderHttp.Count(torrent, "Size"),
            Ratio: DownloaderHttp.Number(torrent, "Ratio") / 1000,
            Category: DownloaderHttp.Text(torrent, "Labels"));
    }

    /// <summary>
    /// A string (cut to <see cref="MaxText"/>), a flag, or a finite number as uTorrent wrote it (so byte counters keep
    /// every digit); anything else is left out.
    /// </summary>
    private static JsonNode? Copy(JsonValue value) =>
        value.TryGetValue<string>(out var text) ? (text.Length > MaxText ? text[..MaxText] : text)
        : value.TryGetValue<bool>(out var flag) ? JsonValue.Create(flag)
        : DownloaderHttp.RawNumber(value);

    [GeneratedRegex("""<div[^>]*\bid\s*=\s*['"]token['"][^>]*>\s*(?<token>[A-Za-z0-9_\-+/=]{1,256})\s*</div>""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TokenPattern();
}
