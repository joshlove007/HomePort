using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace HomePort.Tests.Sso;

/// <summary>
/// A stand-in for Jellyfin or Seerr behind HomePort's HTTP clients: answers by "METHOD /path" and records every
/// request (headers and body) so tests can check what HomePort sent.
/// </summary>
internal sealed class FakeApp : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<FakeRequest, HttpResponseMessage>> _routes = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<FakeRequest> Requests { get; } = new();

    /// <summary>When set, every request fails as if the app were down.</summary>
    public bool Down { get; set; }

    /// <summary>When set, every request throws this (something other than a network failure).</summary>
    public Exception? Failure { get; set; }

    /// <summary>Runs before the routes; a response it returns is sent instead (for example a CSRF refusal).</summary>
    public Func<FakeRequest, HttpResponseMessage?>? Gate { get; set; }

    /// <summary>Runs on every response, for example to add cookies.</summary>
    public Action<HttpResponseMessage>? After { get; set; }

    public void On(string route, Func<FakeRequest, HttpResponseMessage> respond) => _routes[route] = respond;

    public void Reset()
    {
        _routes.Clear();
        Requests.Clear();
        Down = false;
        Failure = null;
        Gate = null;
        After = null;
    }

    public FakeRequest Single(string route) => Assert.Single(Requests, r => r.Route == route);

    public bool Called(string route) => Requests.Any(r => r.Route == route);

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new FakeRequest(
            $"{request.Method.Method} {request.RequestUri!.AbsolutePath}",
            request.RequestUri,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase),
            body);
        Requests.Enqueue(recorded);
        if (Down)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic connection failure");
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        var response = Gate?.Invoke(recorded)
            ?? (_routes.TryGetValue(recorded.Route, out var respond) ? respond(recorded) : new HttpResponseMessage(HttpStatusCode.NotFound));
        After?.Invoke(response);
        return response;
    }
}

internal sealed record FakeRequest(string Route, Uri Url, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : string.Empty;
}
