using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Tests.Plex;

/// <summary>
/// plex.tv's PIN API in memory (https://plex.tv/api/v2/pins), as Plex's public "Authenticating with Plex" guide describes
/// it. Tests approve PINs with <see cref="Approve"/>. All tokens are synthetic.
/// </summary>
internal sealed class FakePlexTv : HttpMessageHandler
{
    private readonly ConcurrentDictionary<long, (string Code, string? Token)> _pins = new();
    private long _lastId = 1000;

    /// <summary>When set, every request answers with this status instead.</summary>
    public HttpStatusCode? Outage { get; set; }

    /// <summary>When set, answers every PIN check (for example a redirect, or a token that isn't token-shaped).</summary>
    public Func<HttpResponseMessage>? CheckAnswer { get; set; }

    public ConcurrentQueue<(HttpMethod Method, Uri Url, string? ClientId, string? Product)> Requests { get; } = new();

    private Func<Task>? _duringCheck;

    /// <summary>Runs once, while the next PIN check is "in flight" (for example to delete the user meanwhile).</summary>
    public void DuringNextCheck(Func<Task> action) => _duringCheck = action;

    public long LastPinId => Interlocked.Read(ref _lastId);

    public void Approve(long pinId, string token) => _pins[pinId] = (_pins[pinId].Code, token);

    public void Forget(long pinId) => _pins.TryRemove(pinId, out _);

    public string CodeOf(long pinId) => _pins[pinId].Code;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!;
        Requests.Enqueue((request.Method, url, Header(request, "X-Plex-Client-Identifier"), Header(request, "X-Plex-Product")));
        Assert.Equal("https://plex.tv", url.GetLeftPart(UriPartial.Authority));
        if (Outage is { } status)
        {
            return new HttpResponseMessage(status);
        }

        if (request.Method == HttpMethod.Post && url.AbsolutePath == "/api/v2/pins")
        {
            Assert.Equal("strong=true", await request.Content!.ReadAsStringAsync(cancellationToken));
            var id = Interlocked.Increment(ref _lastId);
            var code = "code" + Guid.NewGuid().ToString("N")[..20];
            _pins[id] = (code, null);
            return Json(new { id, code, authToken = (string?)null, expiresIn = 1800 });
        }

        if (CheckAnswer is { } answer)
        {
            return answer();
        }

        if (Interlocked.Exchange(ref _duringCheck, null) is { } during)
        {
            await during();
        }

        if (request.Method == HttpMethod.Get && url.AbsolutePath.StartsWith("/api/v2/pins/", StringComparison.Ordinal) &&
            long.TryParse(url.AbsolutePath["/api/v2/pins/".Length..], System.Globalization.CultureInfo.InvariantCulture, out var pinId) &&
            _pins.TryGetValue(pinId, out var pin) &&
            QueryHelpers.ParseQuery(url.Query).TryGetValue("code", out var code2) && code2 == pin.Code)
        {
            return Json(new { id = pinId, code = pin.Code, authToken = pin.Token });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? values.Single() : null;

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
