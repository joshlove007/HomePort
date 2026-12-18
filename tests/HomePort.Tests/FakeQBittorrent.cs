using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace HomePort.Tests;

/// <summary>
/// A stand-in for qBittorrent's Web UI API with synthetic torrents. Like the real server it refuses requests whose
/// Origin/Referer don't name its own host (here it also insists on one of them), answers a wrong login with 200
/// "Fails." and no cookie, and answers 403 for a missing or expired session.
/// </summary>
internal sealed class FakeQBittorrent : HttpMessageHandler
{
    public const string BaseUrl = "http://qbt.test:8080";

    public const string Username = "synthetic-admin";

    public const string Password = "synthetic-password-123";

    /// <summary>Text in the exception thrown when <see cref="Down"/>; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable http://qbt.test:8080/?token=leaky-detail";

    private readonly HashSet<string> _sessions = [];
    private int _nextSession;

    /// <summary>"SID", or "QBT_SID_8080" as newer versions name it.</summary>
    public string CookieName { get; set; } = "SID";

    public bool Down { get; set; }

    public bool TransferFails { get; set; }

    public List<string> Requests { get; } = [];

    public int Logins => Requests.Count(r => r.Contains("login", StringComparison.Ordinal));

    public JsonArray Torrents { get; set; } = Sample();

    /// <summary>Runs while a login request is being answered, before the answer is sent.</summary>
    public Func<Task>? DuringLogin { get; set; }

    /// <summary>A raw torrent list body sent instead of <see cref="Torrents"/>, for malformed answers.</summary>
    public string? RawTorrents { get; set; }

    /// <summary>Drops every session, as qBittorrent does when they time out.</summary>
    public void ExpireSessions()
    {
        lock (_sessions)
        {
            _sessions.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Requests)
        {
            Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
        }

        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        var origin = request.Headers.TryGetValues("Origin", out var origins) ? origins.Single() : null;
        var referer = request.Headers.Referrer?.ToString();
        if ((origin ?? referer) is null || (origin is not null && origin != BaseUrl) || (referer is not null && !referer.StartsWith(BaseUrl + "/", StringComparison.Ordinal)))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (path is "/api/v2/auth/login" or "/login")
        {
            if (DuringLogin is { } duringLogin)
            {
                await duringLogin();
            }

            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (request.Method != HttpMethod.Post || form["username"] != Username || form["password"] != Password)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Fails.") };
            }

            var id = $"session{Interlocked.Increment(ref _nextSession)}";
            lock (_sessions)
            {
                _sessions.Add(id);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Ok.") };
            ok.Headers.Add("Set-Cookie", $"{CookieName}={id}; HttpOnly; path=/; SameSite=Strict");
            return ok;
        }

        if (!HasSession(request))
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("Forbidden") };
        }

        return path switch
        {
            "/api/v2/torrents/info" or "/query/torrents" => Json(RawTorrents ?? Torrents.ToJsonString()),
            "/api/v2/transfer/info" or "/query/transferInfo" when TransferFails => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "/api/v2/transfer/info" or "/query/transferInfo" => Json("""{"dl_info_speed":2097152,"up_info_speed":51200,"connection_status":"connected"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private bool HasSession(HttpRequestMessage request)
    {
        var cookie = request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : string.Empty;
        var prefix = CookieName + "=";
        lock (_sessions)
        {
            return cookie.StartsWith(prefix, StringComparison.Ordinal) && _sessions.Contains(cookie[prefix.Length..]);
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static JsonObject Torrent(string name, string state, double progress, long dlspeed = 0, long upspeed = 0, long eta = 8_640_000) => new()
    {
        ["hash"] = Guid.NewGuid().ToString("N"),
        ["name"] = name,
        ["state"] = state,
        ["progress"] = progress,
        ["dlspeed"] = dlspeed,
        ["upspeed"] = upspeed,
        ["eta"] = eta,
        ["size"] = 1_610_612_736L,
        ["ratio"] = 0.5,
        ["category"] = "linux",
        ["tracker"] = "https://tracker.example/announce?passkey=synthetic-passkey",
        ["magnet_uri"] = "magnet:?xt=urn:btih:abc&tr=https://tracker.example/announce?passkey=synthetic-passkey",
        ["save_path"] = "/downloads",
    };

    public static JsonArray Sample() =>
    [
        Torrent("Debian netinst", "downloading", 0.4567, dlspeed: 1_048_576, eta: 7_380),
        Torrent("Ubuntu desktop", "uploading", 1, upspeed: 20_480),
        Torrent("Fedora workstation", "stalledUP", 1),
        Torrent("Arch iso", "queuedUP", 1),
        Torrent("Mint cinnamon", "pausedUP", 1),
        Torrent("FreeBSD dvd", "stoppedUP", 1),
        Torrent("Alpine minirootfs", "pausedDL", 0.1),
        Torrent("Gentoo stage3", "missingFiles", 0.9),
    ];
}
