using System.Net;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using HomePort.Integrations.RTorrent;

namespace HomePort.Tests.Downloaders;

/// <summary>
/// rTorrent's XML-RPC at <c>/RPC2</c> behind basic authentication (401 when wrong), answering <c>d.multicall2</c> with one
/// array per torrent in the order the commands were asked for. <see cref="Legacy"/> plays an rTorrent before 0.9.7.
/// </summary>
internal sealed partial class FakeRTorrent : FakeDownloader
{
    public const string BaseUrl = "http://rtorrent.test:8080";

    public const string Username = "synthetic-rtorrent";

    public const string Password = "synthetic-rtorrent-password";

    public string RpcPath { get; set; } = "/RPC2";

    /// <summary>Only <c>d.multicall</c>: <c>d.multicall2</c> is a -506 fault.</summary>
    public bool Legacy { get; set; }

    public List<string> Methods { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var method = MethodName().Match(body).Groups[1].Value;
        Record($"{request.Method} {request.RequestUri!.PathAndQuery} {method}");
        lock (Methods)
        {
            Methods.Add(method);
        }

        if (request.Method != HttpMethod.Post || request.RequestUri.PathAndQuery != RpcPath)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (!BasicAuth(request, Username, Password))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (RawAnswer is not null)
        {
            return Xml(RawAnswer);
        }

        if ((method == "d.multicall2" && Legacy) || method is not ("d.multicall2" or "d.multicall"))
        {
            return Xml(Fault(RTorrentClient.MethodNotFound, $"Method '{method}' not defined"));
        }

        var commands = ParamValue().Matches(body).Select(match => HttpUtility.HtmlDecode(match.Groups[1].Value)).Where(p => p.EndsWith('=')).ToList();
        return Xml(Rows(commands, Torrents()));
    }

    public static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };

    public static string Fault(int code, string message) =>
        $"<?xml version=\"1.0\"?><methodResponse><fault><value><struct><member><name>faultCode</name><value><i4>{code}</i4></value></member>" +
        $"<member><name>faultString</name><value><string>{SecurityElement.Escape(message)}</string></value></member></struct></value></fault></methodResponse>";

    private static string Rows(List<string> commands, IEnumerable<Dictionary<string, object>> torrents)
    {
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<methodResponse>\n<params>\n<param><value><array><data>\n");
        foreach (var torrent in torrents)
        {
            xml.Append("<value><array><data>");
            foreach (var command in commands)
            {
                xml.Append(torrent.TryGetValue(command, out var value) ? value switch
                {
                    string text => $"<value><string>{SecurityElement.Escape(text)}</string></value>",
                    _ => $"<value><i8>{value}</i8></value>",
                } : "<value><string></string></value>");
            }

            xml.Append("</data></array></value>\n");
        }

        return xml.Append("</data></array></value></param>\n</params>\n</methodResponse>").ToString();
    }

    private static IEnumerable<Dictionary<string, object>> Torrents() =>
    [
        Torrent("AAA111", "Debian netinst", state: 1, active: 1, complete: 0, done: 0.4567, down: 1_048_576, up: 0, ratio: 500, label: "linux", started: 1_700_000_300),
        Torrent("BBB222", "Ubuntu desktop", state: 1, active: 1, complete: 1, done: 1, down: 0, up: 20_480, ratio: 1500, label: "linux", started: 1_700_000_100),
        Torrent("CCC333", "Fedora workstation", state: 0, active: 0, complete: 1, done: 1, down: 0, up: 0, ratio: 800, label: "", started: 1_700_000_200),
        Torrent("DDD444", "Alpine minirootfs", state: 0, active: 0, complete: 0, done: 0.1, down: 0, up: 0, ratio: 0, label: "private%20stuff", started: 1_700_000_400),
        Torrent("EEE555", "Gentoo & <Arch>", state: 1, active: 0, complete: 0, done: 0.5, down: 0, up: 0, ratio: 0, label: "", started: 1_700_000_000, hashing: 1),
    ];

    private static Dictionary<string, object> Torrent(
        string hash, string name, int state, int active, int complete, double done, long down, long up, long ratio, string label, long started, int hashing = 0)
    {
        const long size = 1_610_612_736L;
        var completed = (long)(size * done);
        return new Dictionary<string, object>
        {
            ["d.hash="] = hash, ["d.name="] = name, ["d.state="] = state, ["d.is_active="] = active, ["d.complete="] = complete,
            ["d.is_hash_checking="] = hashing, ["d.size_bytes="] = size, ["d.completed_bytes="] = completed, ["d.left_bytes="] = size - completed,
            ["d.down.rate="] = down, ["d.up.rate="] = up, ["d.ratio="] = ratio, ["d.custom1="] = label,
            ["d.timestamp.started="] = started, ["d.timestamp.finished="] = 0,
            ["d.peers_accounted="] = active * 3, ["d.peers_complete="] = active * 7, ["d.message="] = "Tracker: https://tracker.test/announce?passkey=synthetic-passkey",
        };
    }

    [GeneratedRegex("<methodName>([^<]*)</methodName>")]
    private static partial Regex MethodName();

    [GeneratedRegex("<string>([^<]*)</string>")]
    private static partial Regex ParamValue();
}

/// <summary>
/// uTorrent's WebUI under <c>/gui/</c>: basic authentication on every call (401 when wrong); <c>token.html</c> hands out
/// a token with its <c>GUID</c> cookie, and a list call with a token or cookie that isn't current is a 400.
/// </summary>
internal sealed class FakeUTorrent : FakeDownloader
{
    public const string BaseUrl = "http://utorrent.test:8080";

    public const string Username = "synthetic-utorrent";

    public const string Password = "synthetic-utorrent-password";

    private int _token = 1;

    public string Token => $"synthetic-token-{_token}";

    public int TokenRequests => Requests.Count(r => r.Contains("token.html", StringComparison.Ordinal));

    /// <summary>The status a stale token gets: 400 (uTorrent 2 and 3), 401 on some builds.</summary>
    public HttpStatusCode StaleStatus { get; set; } = HttpStatusCode.BadRequest;

    /// <summary>Turns down the first list call (401) and starts a new token, as uTorrent can right after a restart.</summary>
    public bool RefuseFirstList { get; set; }

    private bool _refusedOnce;

    /// <summary>Answers every list call as if its token were stale.</summary>
    public bool StaleTokens { get; set; }

    /// <summary>The body of token.html's 401 for wrong credentials, when it should have one.</summary>
    public HttpContent? RefusedTokenPage { get; set; }

    /// <summary>Starts a new token, as uTorrent does after a restart or when one times out.</summary>
    public void RotateToken() => _token++;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        Record($"{request.Method} {request.RequestUri!.PathAndQuery}");
        if (request.Method != HttpMethod.Get || !request.RequestUri.AbsolutePath.StartsWith("/gui/", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (!BasicAuth(request, Username, Password))
        {
            var refused = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (request.RequestUri.AbsolutePath == "/gui/token.html" && RefusedTokenPage is { } page)
            {
                refused.Content = page;
            }

            return refused;
        }

        if (request.RequestUri.AbsolutePath == "/gui/token.html")
        {
            var page = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"<html><div id='token' style='display:none;'>{Token}</div></html>", Encoding.UTF8, "text/html"),
            };
            page.Headers.Add("Set-Cookie", $"GUID=synthetic-guid-{_token}; path=/gui/");
            return page;
        }

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var cookie = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty;
        if (RefuseFirstList && !_refusedOnce)
        {
            _refusedOnce = true;
            RotateToken();
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (StaleTokens || query["token"] != Token || cookie != $"GUID=synthetic-guid-{_token}")
        {
            return new HttpResponseMessage(StaleStatus) { Content = new StringContent("invalid request") };
        }

        return query["list"] != "1" ? Json("{}") : RawAnswer is not null ? Json(RawAnswer) : Json(new JsonObject
        {
            ["build"] = 46_000,
            ["label"] = new JsonArray(new JsonArray("linux", 2)),
            ["torrents"] = new JsonArray(
                Torrent("AAA111", 1 | 8 | 64 | 128, "Debian netinst", 456, 1_048_576, 0, 7_380, "linux"),
                Torrent("BBB222", 1 | 8 | 64 | 128, "Ubuntu desktop", 1000, 0, 20_480, 0, "linux"),
                Torrent("CCC333", 8 | 128, "Fedora workstation", 1000, 0, 0, 0, ""),
                Torrent("DDD444", 1 | 8 | 32 | 128, "Alpine minirootfs", 100, 0, 0, 0, ""),
                Torrent("EEE555", 16 | 8 | 128, "Gentoo stage3", 900, 0, 0, 0, "")),
            ["torrentc"] = "12345",
        });
    }

    private static JsonArray Torrent(string hash, int status, string name, int permille, long down, long up, long eta, string label) =>
    [
        hash, status, name, 1_610_612_736L, permille, 805_306_368L, 402_653_184L, 500, up, down, eta, label, 3, 10, 2, 20, 65_536, 1, 0,
        "https://tracker.test/download?passkey=synthetic-passkey", "https://rss.test/feed?key=synthetic-rss-key", status == (16 | 8 | 128) ? "Error: disk full" : hash == "AAA111" ? "Downloading 45.6 %" : "Downloading",
        "synthetic-stream", 1_700_000_000, 0, "", "/downloads/" + name,
    ];
}

/// <summary>
/// A MyJD-API bridge: <c>GET /</c>, with basic authentication when <see cref="Username"/> is set (401 when wrong),
/// answers JDownloader's state and package lists in the bridge's format.
/// </summary>
internal sealed class FakeJDownloader : FakeDownloader
{
    public const string BaseUrl = "http://myjd.test:8080";

    public const string Username = "synthetic-bridge";

    public const string Password = "synthetic-bridge-password";

    public const string PremiumKey = "synthetic-premium-key";

    public bool RequireLogin { get; set; } = true;

    /// <summary>The bridge's path; anything else (another slash included) is a 404.</summary>
    public string Path { get; set; } = "/";

    public string State { get; set; } = "RUNNING";

    /// <summary>A status to answer with instead (the bridge's 400 "Failed" when it can't reach My.JDownloader).</summary>
    public HttpStatusCode? Status { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        Record($"{request.Method} {request.RequestUri!.AbsolutePath}");
        if (request.Method != HttpMethod.Get || request.RequestUri.AbsolutePath != Path)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (RequireLogin && !BasicAuth(request, Username, Password))
        {
            var refused = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Access denied") };
            refused.Headers.Add("WWW-Authenticate", "Basic realm=\"private\"");
            return refused;
        }

        if (Status is { } status)
        {
            return new HttpResponseMessage(status) { Content = new StringContent("Failed") };
        }

        return RawAnswer is not null ? Json(RawAnswer) : Json(new JsonObject
        {
            ["downloader_state"] = State,
            ["grabber_collecting"] = true,
            ["update_ready"] = false,
            ["packages"] = new JsonObject
            {
                ["downloader"] = new JsonArray(
                    Package("Debian netinst", "1.5 GB", "768.0 MB", 50, "2.0 MB/s", "6m:24s"),
                    Package("Ubuntu desktop", "4.0 GB", "4.0 GB", 100, null, null),
                    Package("Fedora workstation", "2.0 GB", "0", 0, null, null)),
                ["linkgrabber_decrypted"] = new JsonArray(Package("Arch iso", "900.0 MB", "0", 0, null, null)),
                ["linkgrabber_offline"] = false,
                ["linkgrabber_failed"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Gentoo stage3", ["path"] = "/downloads/Gentoo", ["urls"] = $"https://hoster.test/f?key={PremiumKey}",
                    ["url"] = $"https://hoster.test/f?key={PremiumKey}", ["linkids"] = new JsonArray(9), ["uuid"] = 99,
                }),
            },
        });
    }

    private static JsonObject Package(string name, string size, string done, int percent, string? speed, string? eta) => new()
    {
        ["name"] = name,
        ["links"] = 3,
        ["enabled"] = true,
        ["hosts"] = new JsonArray("hoster.test"),
        ["path"] = "/downloads/" + name,
        ["size"] = size,
        ["done"] = done,
        ["percentage"] = percent,
        ["speed"] = speed,
        ["eta"] = eta,
        ["urls"] = $"https://hoster.test/a?key={PremiumKey}\nhttps://hoster.test/b?key={PremiumKey}",
        ["filenames"] = new JsonArray(name + ".part1.rar"),
        ["linkids"] = new JsonArray(1, 2, 3),
        ["uuid"] = 1_700_000_000_123L,
    };
}
