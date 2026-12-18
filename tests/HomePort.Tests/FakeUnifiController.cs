using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Integrations.UniFi;

namespace HomePort.Tests;

/// <summary>
/// A stand-in UniFi controller with synthetic data. Classic mode: <c>GET /</c> redirects, <c>POST /api/login</c> sets
/// <c>unifises</c>. UniFi OS mode: <c>GET /</c> sends <c>X-CSRF-Token</c>, <c>POST /api/auth/login</c> needs it and
/// sets <c>TOKEN</c>, and the Network API is under <c>/proxy/network</c>. Like the real thing, it refuses API calls
/// without a session it issued (401) and wrong credentials.
/// </summary>
internal sealed class FakeUnifiController
{
    public const string Username = "hp-viewer";
    public const string Password = "synthetic-unifi-pass";
    public const string ProbeCsrf = "probe-csrf-0001";
    public const string SessionCsrf = "session-csrf-0002";

    private readonly ConcurrentDictionary<string, bool> _sessions = new();
    private int _logins;
    private int _healthCalls;

    public bool UnifiOs { get; set; }

    /// <summary>Every request fails as if the controller were switched off.</summary>
    public bool Down { get; set; }

    /// <summary>Replaces the health answer (still 200).</summary>
    public string? HealthOverride { get; set; }

    /// <summary>Health calls wait for this before answering (they're counted first).</summary>
    public TaskCompletionSource? Hold { get; set; }

    public int Logins => _logins;

    public int HealthCalls => _healthCalls;

    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Session ids it handed out, to check they never reach a response.</summary>
    public IEnumerable<string> SessionIds => _sessions.Keys;

    /// <summary>The controller restarted: every session is gone.</summary>
    public void ForgetSessions() => _sessions.Clear();

    public HttpMessageHandler Handler() => new Stub(this);

    public static UnifiClient Client(FakeUnifiController controller) =>
        new(new HttpClient(controller.Handler()) { BaseAddress = new Uri("https://unifi.test:8443/") });

    public const string HealthJson = """
        {"meta":{"rc":"ok"},"data":[
          {"subsystem":"wlan","num_user":14,"num_guest":2,"num_iot":0,"tx_bytes-r":125000,"rx_bytes-r":25000,"status":"ok","num_ap":3,"num_adopted":3,"num_disconnected":0,"num_pending":0},
          {"subsystem":"wan","num_gw":1,"num_adopted":1,"status":"ok","wan_ip":"203.0.113.7","gateways":["203.0.113.1"],"num_sta":21,"tx_bytes-r":250000,"rx_bytes-r":1250000,"gw_name":"Test Gateway","isp_name":"Example ISP"},
          {"subsystem":"www","status":"warning","tx_bytes-r":250000,"rx_bytes-r":1250000,"latency":12,"uptime":86400,"drops":1,"xput_up":20.5,"xput_down":250.4,"speedtest_status":"Success","speedtest_ping":9},
          {"subsystem":"lan","status":"error","num_user":7,"num_guest":0,"tx_bytes-r":"5000","rx_bytes-r":4000,"num_sw":2,"num_adopted":2,"num_disconnected":1,"num_pending":0},
          {"subsystem":"vpn","status":"unknown","remote_user_enabled":false,"site_to_site_enabled":false}
        ]}
        """;

    private const string SitesJson = """
        {"meta":{"rc":"ok"},"data":[{"_id":"1","name":"default","desc":"Default"},{"_id":"2","name":"x7k2p9","desc":"Cabin"},{"_id":"3","name":"../bad","desc":"Bad"}]}
        """;

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
        {
            throw new HttpRequestException("Connection refused (synthetic)");
        }

        var path = request.RequestUri!.AbsolutePath;
        Requests.Enqueue($"{request.Method} {path}");
        if (request.Method == HttpMethod.Get && path == "/")
        {
            if (UnifiOs)
            {
                var console = Json(HttpStatusCode.OK, "{}");
                console.Headers.Add("X-CSRF-Token", ProbeCsrf);
                return console;
            }

            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("/manage", UriKind.Relative);
            return redirect;
        }

        if (request.Method == HttpMethod.Get && path == "/manage")
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };
        }

        if (request.Method == HttpMethod.Post && path == (UnifiOs ? "/api/auth/login" : "/api/login"))
        {
            return await LoginAsync(request, cancellationToken);
        }

        var prefix = UnifiOs ? "/proxy/network" : string.Empty;
        if (request.Method != HttpMethod.Get || !path.StartsWith(prefix + "/api/", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (!HasSession(request) || (UnifiOs && Header(request, "X-CSRF-Token") != SessionCsrf))
        {
            return Json(HttpStatusCode.Unauthorized, """{"meta":{"rc":"error","msg":"api.err.LoginRequired"},"data":[]}""");
        }

        var rest = path[prefix.Length..];
        if (rest == "/api/self/sites")
        {
            return Json(HttpStatusCode.OK, SitesJson);
        }

        if (rest is "/api/s/default/stat/health" or "/api/s/x7k2p9/stat/health")
        {
            Interlocked.Increment(ref _healthCalls);
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return Json(HttpStatusCode.OK, HealthOverride ?? HealthJson);
        }

        return Json(HttpStatusCode.BadRequest, """{"meta":{"rc":"error","msg":"api.err.NoSiteContext"},"data":[]}""");
    }

    private async Task<HttpResponseMessage> LoginAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (UnifiOs && Header(request, "X-CSRF-Token") != ProbeCsrf)
        {
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }

        var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (body.GetProperty("username").GetString() != Username || body.GetProperty("password").GetString() != Password)
        {
            return Json(UnifiOs ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest, """{"meta":{"rc":"error","msg":"api.err.Invalid"},"data":[]}""");
        }

        Interlocked.Increment(ref _logins);
        var session = Guid.NewGuid().ToString("N");
        _sessions[session] = true;
        var response = Json(HttpStatusCode.OK, """{"meta":{"rc":"ok"},"data":[]}""");
        if (UnifiOs)
        {
            response.Headers.Add("Set-Cookie", $"TOKEN={session}; path=/; samesite=strict; secure; httponly");
            response.Headers.Add("X-CSRF-Token", SessionCsrf);
        }
        else
        {
            response.Headers.Add("Set-Cookie", $"unifises={session}; Path=/; Secure; HttpOnly");
            response.Headers.Add("Set-Cookie", "csrf_token=classic-csrf; Path=/; Secure");
        }

        return response;
    }

    private bool HasSession(HttpRequestMessage request) =>
        Header(request, "Cookie")?.Split(';').Select(part => part.Trim()).Any(pair =>
            pair.StartsWith(UnifiOs ? "TOKEN=" : "unifises=", StringComparison.Ordinal) && _sessions.ContainsKey(pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..])) == true;

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Stub(FakeUnifiController controller) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            controller.HandleAsync(request, cancellationToken);
    }
}
