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
/// <see cref="IntegrationClients.Create{TClient}"/>.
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
    /// The commands sent and the names their results are passed on under. No paths (<c>d.base_path</c>), tracker messages
    /// (<c>d.message</c>, which can carry an announce URL) or peers.
    /// </summary>
    public static readonly IReadOnlyList<(string Command, string Field)> Columns =
    [
        ("d.hash=", "hash"), ("d.name=", "name"), ("d.state=", "state"), ("d.is_active=", "isActive"), ("d.complete=", "complete"),
        ("d.is_hash_checking=", "isHashChecking"), ("d.size_bytes=", "sizeBytes"), ("d.completed_bytes=", "completedBytes"),
        ("d.left_bytes=", "leftBytes"), ("d.down.rate=", "downRate"), ("d.up.rate=", "upRate"), ("d.ratio=", "ratio"),
        ("d.custom1=", "label"), ("d.timestamp.started=", "started"), ("d.timestamp.finished=", "finished"),
    ];

    /// <summary>
    /// The torrents (in rTorrent's order). rTorrent checks the credentials on every call, so every call goes through
    /// <see cref="DownloaderSessions.CheckedAsync"/>. <paramref name="exactEndpoint"/> sends to the URL as it is (the
    /// override) instead of adding <c>RPC2</c>; a URL already ending in <c>/RPC2</c> is used as it is too.
    /// </summary>
    public Task<DownloaderSnapshot> LoadAsync(
        DownloaderSessions sessions, string key, string? username, string? password, bool exactEndpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var auth = DownloaderHttp.Basic(username, password);
        return sessions.CheckedAsync(App, key, token => ListAsync(auth, exactEndpoint, token), cancellationToken);
    }

    /// <summary>
    /// What the card lists: torrents with the ignored label left out, in the configured order (stable, so equal ones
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

        var ignored = settings.IgnoreLabel.Trim();
        var kept = snapshot.Queue.Where(item => ignored.Length == 0 || !string.Equals(item.Category.Trim(), ignored, StringComparison.OrdinalIgnoreCase));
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
            _ => Sort(kept, item => DownloaderHttp.Number(item.Upstream, "started"), Comparer<double>.Default, descending),
        };
        return snapshot with { Queue = [.. sorted] };
    }

    private static IOrderedEnumerable<DownloadItem> Sort<TKey>(IEnumerable<DownloadItem> items, Func<DownloadItem, TKey> key, IComparer<TKey> comparer, bool descending) =>
        descending ? items.OrderByDescending(key, comparer) : items.OrderBy(key, comparer);

    private async Task<DownloaderSnapshot> ListAsync(AuthenticationHeaderValue? auth, bool exactEndpoint, CancellationToken cancellationToken)
    {
        var commands = Columns.Select(column => column.Command).ToList();
        var (refused, answer) = await CallAsync("d.multicall2", ["", "main", .. commands], auth, exactEndpoint, cancellationToken);
        if (!refused && answer is { FaultCode: MethodNotFound })
        {
            (refused, answer) = await CallAsync("d.multicall", ["main", .. commands], auth, exactEndpoint, cancellationToken);
        }

        if (refused)
        {
            return DownloaderSnapshot.Refused;
        }

        if (answer is not { IsFault: false, Value: List<object?> rows })
        {
            return DownloaderSnapshot.Failed;
        }

        var items = rows.OfType<List<object?>>().Where(row => row.Count >= Columns.Count).Select(Item).ToList();
        return new DownloaderSnapshot(
            DownloaderOutcome.Ok,
            items,
            DownloadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.DownloadSpeed)),
            UploadSpeed: DownloaderHttp.SaturatingSum(items.Select(item => item.UploadSpeed)));
    }

    /// <summary>One call: whether the credentials were refused, and the answer (null when it couldn't be read).</summary>
    private async Task<(bool Refused, XmlRpcAnswer? Answer)> CallAsync(
        string method, IEnumerable<string> parameters, AuthenticationHeaderValue? auth, bool exactEndpoint, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(exactEndpoint)) { Content = new ByteArrayContent(XmlRpc.Call(method, parameters)) };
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

    private Uri Endpoint(bool exact)
    {
        var baseUri = http.BaseAddress ?? throw new InvalidOperationException("The client has no base address.");
        return exact || baseUri.AbsolutePath.EndsWith("/RPC2/", StringComparison.OrdinalIgnoreCase)
            ? new Uri(baseUri.AbsoluteUri[..^1])
            : new Uri("RPC2", UriKind.Relative);
    }

    internal static DownloadItem Item(List<object?> row)
    {
        var torrent = new JsonObject();
        for (var i = 0; i < Columns.Count; i++)
        {
            torrent[Columns[i].Field] = row[i] switch
            {
                string text => text.Length > MaxText ? text[..MaxText] : text,
                // As double: the shared readers (DownloaderHttp.Number) read numbers as double, as parsed JSON gives them.
                long number => (double)number,
                double number => number,
                bool value => value,
                _ => null,
            };
        }

        // ruTorrent keeps its label URL-encoded in d.custom1.
        var label = Uri.UnescapeDataString(DownloaderHttp.Text(torrent, "label"));
        torrent["label"] = label;
        var flag = (string name) => DownloaderHttp.Number(torrent, name) != 0;
        var size = DownloaderHttp.Count(torrent, "sizeBytes");
        var complete = flag("complete");
        var progress = size > 0 ? Math.Clamp((double)DownloaderHttp.Count(torrent, "completedBytes") / size, 0, 1) : complete ? 1 : 0;
        var (kind, state) = flag("isHashChecking") ? (DownloadKind.Checking, "Checking")
            : flag("state") && flag("isActive") ? complete ? (DownloadKind.Seeding, "Seeding") : (DownloadKind.Downloading, "Downloading")
            : complete ? (DownloadKind.Done, "Completed")
            : flag("state") ? (DownloadKind.Paused, "Paused")
            : (DownloadKind.Paused, "Stopped");
        var down = DownloaderHttp.Count(torrent, "downRate");
        var left = DownloaderHttp.Count(torrent, "leftBytes");
        return new DownloadItem(
            torrent,
            DownloaderHttp.Text(torrent, "name"),
            kind,
            state,
            progress,
            down,
            DownloaderHttp.Count(torrent, "upRate"),
            EtaSeconds: kind == DownloadKind.Downloading && down > 0 && left > 0 ? left / down : null,
            Size: size,
            Ratio: DownloaderHttp.Number(torrent, "ratio") / 1000,
            Category: label);
    }
}
