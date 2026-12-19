using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.RTorrent;

/// <summary>
/// rTorrent's XML-RPC interface, from its public documentation: <c>POST &lt;url&gt;/RPC2</c> (the usual mount point
/// behind a web server, often with HTTP basic authentication) with <c>d.multicall2("", "main", "d.hash=", ...)</c>,
/// which answers one array per torrent with the commands' results in order. rTorrent before 0.9.7 only has
/// <c>d.multicall("main", ...)</c>, which is tried when <c>d.multicall2</c> is answered with fault -506 (no such
/// method). Answers are read by <see cref="XmlRpc"/> within <see cref="MaxResponseBytes"/>. Make one per call with
/// <see cref="IntegrationClients.Create{TClient}"/>, for the server of <see cref="RTorrentSettings.Server"/>.
/// </summary>
public sealed class RTorrentClient(HttpClient http)
{
    public const string App = "rtorrent";

    /// <summary>The largest answer read: about 20,000 torrents. Anything bigger is an answer HomePort can't read.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>xmlrpc-c's fault code for a method the server doesn't have.</summary>
    public const int MethodNotFound = -506;

    private const int MaxText = 1000;

    /// <summary>
    /// The commands sent, in order. No paths (<c>d.base_path</c>), tracker messages (<c>d.message</c>, which can carry an
    /// announce URL) or peer addresses; only the counts of connected leechers and seeders.
    /// </summary>
    public static readonly IReadOnlyList<string> Commands =
    [
        "d.hash=", "d.name=", "d.state=", "d.is_active=", "d.complete=", "d.is_hash_checking=", "d.size_bytes=", "d.completed_bytes=",
        "d.left_bytes=", "d.down.rate=", "d.up.rate=", "d.ratio=", "d.custom1=", "d.timestamp.started=", "d.timestamp.finished=",
        "d.peers_accounted=", "d.peers_complete=",
    ];

    /// <summary>
    /// The torrents (in rTorrent's order), from <paramref name="endpoint"/> (<see cref="RTorrentSettings.Endpoint"/>).
    /// rTorrent checks the credentials on every call, so every call goes through <see cref="DownloaderSessions.CheckedAsync"/>.
    /// </summary>
    public Task<DownloaderSnapshot> LoadAsync(
        DownloaderSessions sessions, string key, string? username, string? password, Uri endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(endpoint);
        var auth = DownloaderHttp.Basic(username, password);
        return sessions.CheckedAsync(App, key, token => ListAsync(auth, endpoint, token), cancellationToken);
    }

    /// <summary>
    /// What the card lists: torrents with an ignored label left out, in the configured order (stable, so equal ones
    /// keep rTorrent's order). An unknown sort order sorts by date.
    /// </summary>
    public static DownloaderSnapshot Arrange(DownloaderSnapshot snapshot, RTorrentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);
        if (snapshot.Outcome != DownloaderOutcome.Ok)
        {
            return snapshot;
        }

        var ignored = settings.IgnoredLabels();
        var kept = snapshot.Queue.Where(item => !ignored.Contains(item.Category.Trim(), StringComparer.OrdinalIgnoreCase));
        var order = (settings.SortOrder ?? string.Empty).Trim().ToLowerInvariant();
        var descending = order.EndsWith('d') != settings.ReverseSorting;
        var field = order.Length > 1 ? order[..^1] : string.Empty;
        IOrderedEnumerable<DownloadItem> sorted = field switch
        {
            "name" => Sort(kept, item => item.Name, StringComparer.OrdinalIgnoreCase, descending),
            "size" => Sort(kept, item => item.Size, Comparer<long>.Default, descending),
            "progress" => Sort(kept, item => item.Progress, Comparer<double>.Default, descending),
            "ratio" => Sort(kept, item => item.Ratio ?? 0, Comparer<double>.Default, descending),
            "status" => Sort(kept, item => item.State, StringComparer.OrdinalIgnoreCase, descending),
            "label" => Sort(kept, item => item.Category, StringComparer.OrdinalIgnoreCase, descending),
            "hash" => Sort(kept, item => DownloaderHttp.Text(item.Upstream, "hash"), StringComparer.OrdinalIgnoreCase, descending),
            _ => Sort(kept, item => DownloaderHttp.Number(item.Upstream, "date"), Comparer<double>.Default, descending),
        };
        return snapshot with { Queue = [.. sorted] };
    }

    private static IOrderedEnumerable<DownloadItem> Sort<TKey>(IEnumerable<DownloadItem> items, Func<DownloadItem, TKey> key, IComparer<TKey> comparer, bool descending) =>
        descending ? items.OrderByDescending(key, comparer) : items.OrderBy(key, comparer);

    private async Task<DownloaderSnapshot> ListAsync(AuthenticationHeaderValue? auth, Uri endpoint, CancellationToken cancellationToken)
    {
        var (refused, answer) = await CallAsync("d.multicall2", ["", "main", .. Commands], auth, endpoint, cancellationToken);
        if (!refused && answer is { FaultCode: MethodNotFound })
        {
            (refused, answer) = await CallAsync("d.multicall", ["main", .. Commands], auth, endpoint, cancellationToken);
        }

        if (refused)
        {
            return DownloaderSnapshot.Refused;
        }

        if (answer is not { IsFault: false, Value: List<object?> rows })
        {
            return DownloaderSnapshot.Failed;
        }

        var items = rows.OfType<List<object?>>().Where(row => row.Count >= Commands.Count).Select(Item).ToList();
        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            items,
            DownloadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.DownloadSpeed)),
            UploadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.UploadSpeed)));
    }

    /// <summary>One call: whether the credentials were refused, and the answer (null when it couldn't be read).</summary>
    private async Task<(bool Refused, XmlRpcAnswer? Answer)> CallAsync(
        string method, IEnumerable<string> parameters, AuthenticationHeaderValue? auth, Uri endpoint, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(XmlRpc.Call(method, parameters)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        request.Headers.Authorization = auth;
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (true, null);
        }

        if (!answer.IsSuccess || answer.Body is null)
        {
            return (false, null);
        }

        try
        {
            return (false, XmlRpc.Read(answer.Body, MaxResponseBytes));
        }
        catch (FormatException)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// One torrent. Its <see cref="DownloadItem.Upstream"/> is the Organizr-compatible row: <c>hash</c>, <c>name</c>,
    /// <c>state</c> (<c>on</c> while started, else <c>off</c>), <c>status</c> (what it's doing, as the card says it),
    /// <c>size</c>, <c>downloaded</c> and <c>left</c> (bytes), <c>downRate</c>, <c>upRate</c> (bytes/s), <c>ratio</c>
    /// (rTorrent's thousandths), <c>label</c> (decoded), <c>leech</c> and <c>seed</c> (connected leechers and seeders),
    /// <c>date</c> and <c>finished</c> (unix times).
    /// </summary>
    internal static DownloadItem Item(List<object?> row)
    {
        string Text(int i) => row[i] is string text ? (text.Length > MaxText ? text[..MaxText] : text) : string.Empty;
        long Number(int i) => row[i] switch
        {
            long number => number,
            double number when double.IsFinite(number) => (long)Math.Clamp(number, -9e18, 9e18),
            _ => 0,
        };
        long Count(int i) => Math.Max(Number(i), 0);

        // ruTorrent keeps its label URL-encoded in d.custom1.
        var label = Uri.UnescapeDataString(Text(12));
        var started = Number(2) != 0;
        var active = Number(3) != 0;
        var complete = Number(4) != 0;
        var size = Count(6);
        var progress = size > 0 ? Math.Clamp((double)Count(7) / size, 0, 1) : complete ? 1 : 0;
        var (kind, state) = Number(5) != 0 ? (DownloadKind.Checking, "Checking")
            : started && active ? complete ? (DownloadKind.Seeding, "Seeding") : (DownloadKind.Downloading, "Downloading")
            : complete ? (DownloadKind.Done, "Completed")
            : started ? (DownloadKind.Paused, "Paused")
            : (DownloadKind.Paused, "Stopped");
        var down = Count(9);
        var left = Count(8);
        var compat = new JsonObject
        {
            ["hash"] = Text(0),
            ["name"] = Text(1),
            ["state"] = started ? "on" : "off",
            ["status"] = state,
            ["size"] = size,
            ["downloaded"] = Count(7),
            ["left"] = left,
            ["downRate"] = down,
            ["upRate"] = Count(10),
            ["ratio"] = Count(11),
            ["label"] = label,
            ["leech"] = Count(15),
            ["seed"] = Count(16),
            ["date"] = Count(13),
            ["finished"] = Count(14),
        };
        return new DownloadItem(
            compat,
            Text(1),
            kind,
            state,
            progress,
            down,
            Count(10),
            EtaSeconds: kind == DownloadKind.Downloading && down > 0 && left > 0 ? left / down : null,
            Size: size,
            Ratio: Count(11) / 1000.0,
            Category: label);
    }
}
