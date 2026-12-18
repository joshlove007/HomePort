using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HomePort.Tests.DnsWidgets;

/// <summary>
/// A stand-in for Pi-hole v6's API with synthetic numbers, for any number of hosts (each its own Pi-hole with its own
/// password). Like the real one it trades the password for a session id at <c>POST /api/auth</c>, wants the id in the
/// <c>X-FTL-SID</c> header (401 without a valid one), ends it on <c>DELETE /api/auth</c>, and has only a few session
/// slots: a sign-in beyond them is refused with 429.
/// </summary>
internal sealed class FakePihole : HttpMessageHandler
{
    public const string BaseUrl = "http://pihole.test";

    public const string SecondUrl = "http://pihole2.test:8080";

    public const string Password = "synthetic-pihole-password";

    public const string SecondPassword = "synthetic-second-password";

    public const string ErrorDetail = "unreachable http://pihole.test/?password=leaky-detail";

    private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal);
    private int _nextSession;

    public ConcurrentQueue<string> RequestLog { get; } = new();

    public IReadOnlyList<string> Requests => [.. RequestLog];

    public int Logins => Requests.Count(r => r.StartsWith("POST ", StringComparison.Ordinal));

    public int Logouts => Requests.Count(r => r.StartsWith("DELETE ", StringComparison.Ordinal));

    public int OpenSessions => _sessions.Count;

    public int MaxSessions { get; set; } = 4;

    /// <summary>Hosts whose Pi-hole has no password: no sign-in needed, and <c>POST /api/auth</c> gives no session id.</summary>
    public HashSet<string> Open { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Down { get; set; }

    /// <summary>A raw summary body sent instead of the synthetic one.</summary>
    public string? RawSummary { get; set; }

    /// <summary>The summary body never finishes arriving.</summary>
    public bool StallSummary { get; set; }

    /// <summary>The top domains call can't connect.</summary>
    public bool TopDown { get; set; }

    /// <summary>The top domains body never finishes arriving.</summary>
    public bool StallTop { get; set; }

    /// <summary>Sign-ins work, but every other call is refused with 401 as if the session weren't valid.</summary>
    public bool RejectSessions { get; set; }

    public void ExpireSessions() => _sessions.Clear();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        RequestLog.Enqueue($"{request.Method} {uri.Authority}{uri.PathAndQuery}");
        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        var host = uri.Authority;
        if (uri.AbsolutePath == "/api/auth")
        {
            return request.Method == HttpMethod.Post ? await LoginAsync(request, host, cancellationToken) : Logout(request);
        }

        if (RejectSessions || (!Open.Contains(host) && !HasSession(request, host)))
        {
            return Json(HttpStatusCode.Unauthorized, """{"error":{"key":"unauthorized","message":"Unauthorized","hint":null},"took":0.001}""");
        }

        return uri.AbsolutePath switch
        {
            "/api/stats/summary" when StallSummary => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) },
            "/api/stats/summary" => Json(HttpStatusCode.OK, RawSummary ?? Summary(host)),
            "/api/stats/top_domains" when TopDown => throw new HttpRequestException(ErrorDetail),
            "/api/stats/top_domains" when StallTop => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) },
            "/api/stats/top_domains" when uri.Query.Contains("blocked=true", StringComparison.Ordinal) => Json(HttpStatusCode.OK, TopBlocked(host)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private async Task<HttpResponseMessage> LoginAsync(HttpRequestMessage request, string host, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (Open.Contains(host))
        {
            return Json(HttpStatusCode.OK, """{"session":{"valid":true,"totp":false,"sid":null,"validity":-1},"took":0.001}""");
        }

        var expected = host == new Uri(SecondUrl).Authority ? SecondPassword : Password;
        if (body.RootElement.GetProperty("password").GetString() != expected)
        {
            return Json(HttpStatusCode.Unauthorized, """{"error":{"key":"unauthorized","message":"Unauthorized","hint":null},"took":0.001}""");
        }

        if (_sessions.Count >= MaxSessions)
        {
            return Json(HttpStatusCode.TooManyRequests, """{"error":{"key":"api_seats_exceeded","message":"API seats exceeded","hint":null},"took":0.001}""");
        }

        var sid = $"synthetic-sid-{Interlocked.Increment(ref _nextSession)}+/=";
        _sessions[sid] = host;
        return Json(HttpStatusCode.OK, $$"""{"session":{"valid":true,"totp":false,"sid":"{{sid}}","csrf":"synthetic-csrf","validity":300},"took":0.001}""");
    }

    private HttpResponseMessage Logout(HttpRequestMessage request)
    {
        var sid = request.Headers.TryGetValues("X-FTL-SID", out var values) ? values.Single() : string.Empty;
        return _sessions.TryRemove(sid, out _) ? new HttpResponseMessage(HttpStatusCode.NoContent) : new HttpResponseMessage(HttpStatusCode.Unauthorized);
    }

    private bool HasSession(HttpRequestMessage request, string host) =>
        request.Headers.TryGetValues("X-FTL-SID", out var values) && _sessions.TryGetValue(values.Single(), out var owner) && owner == host;

    private static string Summary(string host) => host == new Uri(SecondUrl).Authority
        ? """{"queries":{"total":1000,"blocked":250,"percent_blocked":25.0,"unique_domains":40},"clients":{"active":3,"total":5},"gravity":{"domains_being_blocked":5000,"last_update":1725194639},"took":0.002}"""
        : """{"queries":{"total":7497,"blocked":3465,"percent_blocked":46.218487,"unique_domains":445,"forwarded":4,"cached":9,"types":{"A":1}},"clients":{"active":10,"total":22},"gravity":{"domains_being_blocked":104994,"last_update":1725194639},"took":0.003}""";

    private static string TopBlocked(string host) => host == new Uri(SecondUrl).Authority
        ? """{"domains":[{"domain":"ads.example","count":100}],"total_queries":1000,"blocked_queries":250}"""
        : """{"domains":[{"domain":"ads.example","count":900},{"domain":"tracker.example","count":500}],"total_queries":7497,"blocked_queries":3465}""";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>A body that never ends: reads wait until they're cancelled.</summary>
internal sealed class StallingStream : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => 0; set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
