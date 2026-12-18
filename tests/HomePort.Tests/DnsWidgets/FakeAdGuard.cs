using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace HomePort.Tests.DnsWidgets;

/// <summary>
/// A stand-in for AdGuard Home's API with synthetic numbers. Like the real one it wants HTTP basic authentication on
/// every call when it has users (401 without the right one) and lists top domains as one-property objects.
/// </summary>
internal sealed class FakeAdGuard : HttpMessageHandler
{
    public const string BaseUrl = "http://adguard.test:3000";

    public const string Username = "synthetic-admin";

    public const string Password = "synthetic-adguard-password";

    public const string ErrorDetail = "unreachable http://adguard.test:3000/?password=leaky-detail";

    public ConcurrentQueue<string> RequestLog { get; } = new();

    public IReadOnlyList<string> Requests => [.. RequestLog];

    /// <summary>Whether AdGuard Home has users; without, any or no sign-in is fine.</summary>
    public bool RequireAuth { get; set; } = true;

    public bool Down { get; set; }

    public bool FilteringFails { get; set; }

    /// <summary>The filtering status call can't connect.</summary>
    public bool FilteringDown { get; set; }

    /// <summary>The filtering status body never finishes arriving.</summary>
    public bool StallFiltering { get; set; }

    public string? RawStats { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestLog.Enqueue($"{request.Method} {request.RequestUri!.PathAndQuery}");
        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));
        if (RequireAuth && request.Headers.Authorization?.ToString() != expected)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Unauthorized") });
        }

        return Task.FromResult(request.RequestUri.AbsolutePath switch
        {
            "/control/stats" => Json(RawStats ?? Stats),
            "/control/filtering/status" when FilteringDown => throw new HttpRequestException(ErrorDetail),
            "/control/filtering/status" when StallFiltering => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) },
            "/control/filtering/status" when FilteringFails => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "/control/filtering/status" => Json(Filtering),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    private const string Stats = """
        {"time_units":"hours","num_dns_queries":12345,"num_blocked_filtering":2469,"num_replaced_safebrowsing":3,"num_replaced_safesearch":4,
         "num_replaced_parental":5,"avg_processing_time":0.01234,
         "top_queried_domains":[{"popular.example":5000},{"cdn.example":3000}],
         "top_blocked_domains":[{"ads.example":1200},{"tracker.example":800}],
         "top_clients":[{"192.0.2.55":9000}],
         "dns_queries":[1,2,3],"blocked_filtering":[0,1,0]}
        """;

    private const string Filtering = """
        {"enabled":true,"interval":24,
         "filters":[{"enabled":true,"id":1,"name":"List A","rules_count":50000,"url":"https://lists.example/a.txt"},
                    {"enabled":false,"id":2,"name":"List B","rules_count":99999,"url":"https://lists.example/b.txt"},
                    {"enabled":true,"id":3,"name":"List C","rules_count":1234,"url":"https://lists.example/c.txt"}],
         "user_rules":["||blocked.example^"]}
        """;

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
