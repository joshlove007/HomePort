using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace HomePort.Tests.Downloaders;

/// <summary>Shared bits of the fake download clients: request log, "down" switch, JSON answers.</summary>
internal abstract class FakeDownloader : HttpMessageHandler
{
    /// <summary>Text in the exception thrown when <see cref="Down"/>; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable http://downloader.test/?apikey=leaky-detail";

    public bool Down { get; set; }

    /// <summary>A raw body sent instead of the normal answer to data calls, for malformed answers.</summary>
    public string? RawAnswer { get; set; }

    public List<string> Requests { get; } = [];

    protected void Record(string what)
    {
        lock (Requests)
        {
            Requests.Add(what);
        }
    }

    private int _calls;

    /// <summary>How long each answer takes (those <see cref="DelayWhen"/> picks, all when it's null), so calls overlap or stall.</summary>
    public TimeSpan Delay { get; set; }

    public Func<HttpRequestMessage, bool>? DelayWhen { get; set; }

    /// <summary>
    /// When set, the answers <see cref="DelayWhen"/> picks wait until it completes, ignoring cancellation: an app that
    /// never answers on a connection that never notices, so the attempt waiting for it outlives every caller.
    /// </summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Requests received, counted when they arrive (before any delay).</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Released once for each request that reached <see cref="Hold"/> and waits there.</summary>
    public SemaphoreSlim Held { get; } = new(0);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Held.Dispose();
        }

        base.Dispose(disposing);
    }

    protected async Task ThrowIfDownAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var picked = DelayWhen?.Invoke(request) ?? true;
        if (Delay > TimeSpan.Zero && picked)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        if (Hold is { } hold && picked)
        {
            Held.Release();
            await hold.Task;
        }

        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }
    }

    protected static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected static HttpResponseMessage Json(JsonNode json) => Json(json.ToJsonString());

    protected static bool BasicAuth(HttpRequestMessage request, string username, string password) =>
        request.Headers.Authorization is { Scheme: "Basic" } auth &&
        Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter ?? string.Empty)) == $"{username}:{password}";
}

/// <summary>SABnzbd's API with a synthetic queue and history. A wrong or missing key gets SABnzbd's JSON error.</summary>
internal sealed class FakeSabnzbd : FakeDownloader
{
    public const string BaseUrl = "http://sab.test:8080";

    public const string ApiKey = "synthetic0sab0api0key0123456789ab";

    public const string ArchivePassword = "synthetic-archive-password";

    public const string IndexerKey = "synthetic-indexer-key";

    public bool Paused { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var mode = query["mode"];
        Record($"{request.Method} {request.RequestUri.AbsolutePath} {mode} limit={query["limit"]}");
        if (request.RequestUri.AbsolutePath != "/api" || query["output"] != "json")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (query["apikey"] != ApiKey)
        {
            var error = string.IsNullOrEmpty(query["apikey"]) ? "API Key Required" : "API Key Incorrect";
            return Json(new JsonObject { ["status"] = false, ["error"] = error });
        }

        return mode switch
        {
            "queue" when RawAnswer is not null => Json(RawAnswer),
            "queue" => Json(Queue()),
            "history" => Json(History()),
            "pause" or "resume" => Pause(mode == "pause"),
            _ => Json(new JsonObject { ["status"] = false, ["error"] = "not implemented" }),
        };
    }

    private HttpResponseMessage Pause(bool pause)
    {
        Paused = pause;
        return Json(new JsonObject { ["status"] = true });
    }

    private JsonObject Queue() => new()
    {
        ["queue"] = new JsonObject
        {
            ["status"] = Paused ? "Paused" : "Downloading",
            ["paused"] = Paused,
            ["kbpersec"] = "2048.00",
            ["noofslots_total"] = 3,
            ["slots"] = new JsonArray(
                Slot("Debian.netinst", "Downloading", "45", "1024.00", "0:02:03"),
                Slot("Ubuntu.desktop", "Queued", "0", "2048.00", "0:00:00"),
                Slot("Fedora.workstation", "Paused", "10", "512.00", "0:00:00")),
        },
    };

    private static JsonObject Slot(string name, string status, string percentage, string mb, string timeleft) => new()
    {
        ["nzo_id"] = $"SABnzbd_nzo_{name}",
        ["filename"] = name,
        ["status"] = status,
        ["percentage"] = percentage,
        ["mb"] = mb,
        ["mbleft"] = "100.00",
        ["timeleft"] = timeleft,
        ["cat"] = "linux",
        ["password"] = ArchivePassword,
        ["script"] = "/scripts/synthetic.py",
    };

    private static JsonObject History() => new()
    {
        ["history"] = new JsonObject
        {
            ["noofslots"] = 2,
            ["slots"] = new JsonArray(
                Finished("Arch.iso", "Completed", 1_700_000_000),
                Finished("Gentoo.stage3", "Failed", 1_699_990_000)),
        },
    };

    private static JsonObject Finished(string name, string status, long completed) => new()
    {
        ["nzo_id"] = $"SABnzbd_nzo_{name}",
        ["name"] = name,
        ["status"] = status,
        ["category"] = "*",
        ["bytes"] = 1_610_612_736L,
        ["completed"] = completed,
        ["storage"] = "/downloads/complete/" + name,
        ["url"] = $"https://indexer.test/get?apikey={IndexerKey}",
        ["password"] = ArchivePassword,
        ["fail_message"] = status == "Failed" ? "Unpacking failed" : "",
    };
}

/// <summary>NZBGet's JSON-RPC with HTTP basic authentication (401 when it's wrong).</summary>
internal sealed class FakeNzbget : FakeDownloader
{
    public const string BaseUrl = "http://nzbget.test:6789";

    public const string Username = "synthetic-nzbget";

    public const string Password = "synthetic-nzbget-password";

    public const string UnpackPassword = "synthetic-unpack-password";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
        var method = body?["method"]?.GetValue<string>();
        Record($"{request.Method} {request.RequestUri!.AbsolutePath} {method}");
        if (request.Method != HttpMethod.Post || request.RequestUri.AbsolutePath != "/jsonrpc" || body?["params"] is not JsonArray)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (!BasicAuth(request, Username, Password))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        return method switch
        {
            "listgroups" when RawAnswer is not null => Json(RawAnswer),
            "listgroups" => Json(new JsonObject { ["version"] = "1.1", ["result"] = Groups() }),
            "status" => Json("""{"version":"1.1","result":{"DownloadRate":1048576,"DownloadPaused":true}}"""),
            "history" => Json(new JsonObject { ["version"] = "1.1", ["result"] = History() }),
            _ => Json("""{"version":"1.1","error":{"name":"JSONRPCError","code":1,"message":"Invalid procedure"}}"""),
        };
    }

    private static JsonArray Groups() =>
    [
        new JsonObject
        {
            ["NZBID"] = 1, ["NZBName"] = "Debian.netinst", ["Status"] = "DOWNLOADING", ["Category"] = "linux",
            ["FileSizeLo"] = 0, ["FileSizeHi"] = 1, ["FileSizeMB"] = 4096, ["RemainingSizeLo"] = 1_073_741_824, ["RemainingSizeHi"] = 0, ["RemainingSizeMB"] = 1024,
            ["DestDir"] = "/downloads/intermediate/Debian", ["URL"] = "https://indexer.test/get?apikey=synthetic-indexer-key",
            ["Parameters"] = new JsonArray(new JsonObject { ["Name"] = "*Unpack:Password", ["Value"] = UnpackPassword }),
        },
        new JsonObject { ["NZBID"] = 2, ["NZBName"] = "Ubuntu.desktop", ["Status"] = "QUEUED", ["FileSizeMB"] = 2048, ["RemainingSizeMB"] = 2048 },
        new JsonObject { ["NZBID"] = 3, ["NZBName"] = "Arch.iso", ["Status"] = "UNPACKING", ["FileSizeMB"] = 800, ["RemainingSizeMB"] = 0 },
    ];

    private static JsonArray History() =>
    [
        new JsonObject { ["NZBID"] = 9, ["Name"] = "Mint.cinnamon", ["Status"] = "SUCCESS/ALL", ["FileSizeMB"] = 3000, ["HistoryTime"] = 1_700_000_000, ["DestDir"] = "/downloads/Mint" },
        new JsonObject { ["NZBID"] = 8, ["Name"] = "Gentoo.stage3", ["Status"] = "FAILURE/PAR", ["FileSizeMB"] = 400, ["HistoryTime"] = 1_699_000_000 },
    ];
}

/// <summary>
/// Transmission's RPC at <c>/transmission/rpc</c>: basic authentication (401 when wrong) and the session id handshake
/// (409 with the id to use whenever the request's id isn't the current one).
/// </summary>
internal sealed class FakeTransmission : FakeDownloader
{
    public const string BaseUrl = "http://transmission.test:9091";

    public const string Username = "synthetic-transmission";

    public const string Password = "synthetic-transmission-password";

    private int _session = 1;

    public string SessionId => $"synthetic-session-{_session}";

    public int Conflicts { get; private set; }

    public string RpcPath { get; set; } = "/transmission/rpc";

    /// <summary>The password Transmission takes; set another to change it in the app behind HomePort's back.</summary>
    public string AcceptedPassword { get; set; } = Password;

    /// <summary>Starts a new session, as Transmission does after a restart.</summary>
    public void RotateSession() => _session++;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        Record($"{request.Method} {request.RequestUri!.AbsolutePath}");
        if (request.Method != HttpMethod.Post || request.RequestUri.AbsolutePath != RpcPath)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (!BasicAuth(request, Username, AcceptedPassword))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (!request.Headers.TryGetValues("X-Transmission-Session-Id", out var ids) || ids.Single() != SessionId)
        {
            Conflicts++;
            var conflict = new HttpResponseMessage(HttpStatusCode.Conflict);
            conflict.Headers.Add("X-Transmission-Session-Id", SessionId);
            return conflict;
        }

        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        if (body["method"]?.GetValue<string>() != "torrent-get")
        {
            return Json("""{"result":"method name not recognized","arguments":{}}""");
        }

        return RawAnswer is not null ? Json(RawAnswer) : Json(new JsonObject { ["result"] = "success", ["arguments"] = new JsonObject { ["torrents"] = Torrents() } });
    }

    private static JsonArray Torrents() =>
    [
        Torrent(1, "Debian netinst", status: 4, percentDone: 0.4567, rateDownload: 1_048_576, eta: 7_380),
        Torrent(2, "Ubuntu desktop", status: 6, percentDone: 1, rateUpload: 20_480),
        Torrent(3, "Fedora workstation", status: 0, percentDone: 1),
        Torrent(4, "Alpine minirootfs", status: 0, percentDone: 0.1),
        Torrent(5, "Gentoo stage3", status: 4, percentDone: 0.9, error: 3),
    ];

    private static JsonObject Torrent(int id, string name, int status, double percentDone, long rateDownload = 0, long rateUpload = 0, long eta = -1, int error = 0) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["status"] = status,
        ["percentDone"] = percentDone,
        ["rateDownload"] = rateDownload,
        ["rateUpload"] = rateUpload,
        ["eta"] = eta,
        ["sizeWhenDone"] = 1_610_612_736L,
        ["uploadRatio"] = 0.5,
        ["error"] = error,
        ["errorString"] = error == 0 ? "" : "Tracker gave an error: https://tracker.test/announce?passkey=synthetic-passkey",
        ["labels"] = new JsonArray("linux"),
        ["downloadDir"] = "/downloads",
        ["trackers"] = new JsonArray(new JsonObject { ["announce"] = "https://tracker.test/announce?passkey=synthetic-passkey" }),
    };
}

/// <summary>Deluge's web JSON-RPC at <c>/json</c>: <c>auth.login</c> sets <c>_session_id</c>; a missing session is error code 1.</summary>
internal sealed class FakeDeluge : FakeDownloader
{
    public const string BaseUrl = "http://deluge.test:8112";

    public const string Password = "synthetic-deluge-password";

    private readonly HashSet<string> _sessions = [];
    private int _next;

    public bool Connected { get; set; } = true;

    public int Logins => Requests.Count(r => r.EndsWith("auth.login", StringComparison.Ordinal));

    public void ExpireSessions()
    {
        lock (_sessions)
        {
            _sessions.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await ThrowIfDownAsync(request, cancellationToken);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        var method = body["method"]!.GetValue<string>();
        Record($"{request.Method} {request.RequestUri!.AbsolutePath} {method}");
        if (request.Method != HttpMethod.Post || request.RequestUri.AbsolutePath != "/json")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (method == "auth.login")
        {
            if (body["params"]![0]!.GetValue<string>() != Password)
            {
                return Json("""{"result":false,"error":null,"id":1}""");
            }

            var id = $"syntheticsession{Interlocked.Increment(ref _next)}";
            lock (_sessions)
            {
                _sessions.Add(id);
            }

            var ok = Json("""{"result":true,"error":null,"id":1}""");
            ok.Headers.Add("Set-Cookie", $"_session_id={id}; Expires=Fri, 01 Jan 2100 00:00:00 GMT; Path=/json");
            return ok;
        }

        var cookie = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty;
        bool known;
        lock (_sessions)
        {
            known = cookie.StartsWith("_session_id=", StringComparison.Ordinal) && _sessions.Contains(cookie["_session_id=".Length..]);
        }

        if (!known)
        {
            return Json("""{"result":null,"error":{"message":"Not authenticated","code":1},"id":1}""");
        }

        if (method != "web.update_ui")
        {
            return Json("""{"result":null,"error":{"message":"Unknown method","code":2},"id":1}""");
        }

        if (RawAnswer is not null)
        {
            return Json(RawAnswer);
        }

        return Json(new JsonObject
        {
            ["result"] = Connected
                ? new JsonObject
                {
                    ["connected"] = true,
                    ["torrents"] = new JsonObject
                    {
                        ["aaa111"] = Torrent("Debian netinst", "Downloading", 45.67, 1_048_576, 0, 7_380),
                        ["bbb222"] = Torrent("Ubuntu desktop", "Seeding", 100, 0, 20_480, 0),
                        ["ccc333"] = Torrent("Fedora workstation", "Paused", 100, 0, 0, 0),
                    },
                    ["stats"] = new JsonObject { ["download_rate"] = 2_097_152, ["upload_rate"] = 51_200 },
                }
                : new JsonObject { ["connected"] = false, ["torrents"] = null, ["stats"] = new JsonObject() },
            ["error"] = null,
            ["id"] = 1,
        });
    }

    private static JsonObject Torrent(string name, string state, double progress, long down, long up, long eta) => new()
    {
        ["name"] = name,
        ["state"] = state,
        ["progress"] = progress,
        ["download_payload_rate"] = down,
        ["upload_payload_rate"] = up,
        ["eta"] = eta,
        ["total_wanted"] = 1_610_612_736L,
        ["ratio"] = 0.5,
        ["label"] = "linux",
        ["save_path"] = "/downloads",
        ["tracker"] = "https://tracker.test/announce?passkey=synthetic-passkey",
    };
}
