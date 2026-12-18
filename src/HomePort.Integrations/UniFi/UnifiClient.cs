using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace HomePort.Integrations.UniFi;

/// <summary>How a controller was found to work: a UniFi OS console (with its CSRF token) or a classic controller.</summary>
public sealed record UnifiProbe(bool UnifiOs, string? CsrfToken)
{
    public static UnifiProbe Classic { get; } = new(false, null);
}

/// <summary>A signed-in session: the cookies the controller set and, on UniFi OS, the CSRF token. Kept in memory only.</summary>
public sealed record UnifiSession(bool UnifiOs, string Cookie, string? CsrfToken);

/// <summary>A controller's answer: its HTTP status and, when that was a success with UniFi's <c>rc: ok</c> envelope, the JSON.</summary>
public sealed record UnifiReply(HttpStatusCode Status, JsonElement? Body)
{
    public bool IsSuccess => (int)Status is >= 200 and < 300 && Body is not null;
}

/// <summary>
/// Talks to a UniFi Network controller, written from Ubiquiti's public API behaviour. Classic controllers sign in at
/// <c>/api/login</c> and serve <c>/api/s/&lt;site&gt;/...</c>; UniFi OS consoles sign in at <c>/api/auth/login</c>,
/// send an <c>X-CSRF-Token</c> header, and serve the Network app under <c>/proxy/network/</c>. The session cookies
/// are sent by hand because integration clients have no cookie jar.
/// </summary>
public sealed class UnifiClient(HttpClient http)
{
    /// <summary>Largest JSON body read from the controller; health and site lists are a few KB.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    private const string CsrfHeader = "X-CSRF-Token";
    private const int MaxRedirects = 3;
    private const int MaxCookies = 16;
    private const int MaxCookieLength = 16 * 1024;

    /// <summary>
    /// <c>GET /</c>: a UniFi OS console answers with an <c>X-CSRF-Token</c> header, a classic controller doesn't (it
    /// redirects to its web app). Redirects are only followed on the same scheme, host and port.
    /// </summary>
    public async Task<UnifiProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        using var deadline = Deadline(cancellationToken);
        var target = http.BaseAddress!;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (Header(response, CsrfHeader) is { } token)
            {
                return new UnifiProbe(true, token);
            }

            if (hop >= MaxRedirects || (int)response.StatusCode is < 300 or > 399 || response.Headers.Location is not { } location)
            {
                return UnifiProbe.Classic;
            }

            var next = new Uri(target, location);
            if (!IsSameServer(next))
            {
                return UnifiProbe.Classic;
            }

            target = next;
        }
    }

    /// <summary>Signs in; null when the controller refused (any non-2xx answer, or no session cookie).</summary>
    public async Task<UnifiSession?> LoginAsync(UnifiProbe probe, string username, string password, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, probe.UnifiOs ? "api/auth/login" : "api/login")
        {
            Content = JsonContent.Create(new { username, password, remember = true, strict = true }),
        };
        if (probe.UnifiOs && probe.CsrfToken is not null)
        {
            request.Headers.TryAddWithoutValidation(CsrfHeader, probe.CsrfToken);
        }

        using var deadline = Deadline(cancellationToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode || SessionCookie(response) is not { } cookie)
        {
            return null;
        }

        return new UnifiSession(probe.UnifiOs, cookie, Header(response, CsrfHeader) ?? probe.CsrfToken);
    }

    /// <summary>
    /// A Network API call such as <c>api/s/default/stat/health</c> (relative, no leading slash; UniFi OS gets the
    /// <c>proxy/network/</c> prefix). A 2xx answer whose body can't be read (too large, broken compression, not JSON)
    /// comes back without a body, so <see cref="UnifiReply.IsSuccess"/> is false.
    /// </summary>
    public async Task<UnifiReply> GetAsync(UnifiSession session, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, (session.UnifiOs ? "proxy/network/" : string.Empty) + path);
        request.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
        if (session.UnifiOs && session.CsrfToken is not null)
        {
            request.Headers.TryAddWithoutValidation(CsrfHeader, session.CsrfToken);
        }

        using var deadline = Deadline(cancellationToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            return new UnifiReply(response.StatusCode, null);
        }

        try
        {
            // Anything but UniFi's {"meta": {"rc": "ok"}, "data": [...]} envelope is a failed request, even with a 2xx status.
            var body = await ReadJsonAsync(response, deadline.Token);
            return new UnifiReply(response.StatusCode, IsOkEnvelope(body) ? body : null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Decompression and parsing throw all sorts (InvalidDataException, InvalidOperationException, JsonException...);
            // whatever the body did wrong, the request failed.
            return new UnifiReply(response.StatusCode, null);
        }
    }

    /// <summary>
    /// The whole call within the client's timeout, reading the body included: with <c>ResponseHeadersRead</c>,
    /// <see cref="HttpClient.Timeout"/> alone stops counting once the headers are in. When it fires, the call throws
    /// <see cref="OperationCanceledException"/> while the caller's own token is still uncancelled.
    /// </summary>
    private CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        return deadline;
    }

    private static bool IsOkEnvelope(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object &&
        body.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        meta.TryGetProperty("rc", out var rc) && rc.ValueKind == JsonValueKind.String && rc.ValueEquals("ok") &&
        body.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array;

    private bool IsSameServer(Uri uri) =>
        uri.Scheme == http.BaseAddress!.Scheme &&
        string.Equals(uri.Host, http.BaseAddress.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == http.BaseAddress.Port;

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 and < 4096 } value ? value : null;

    /// <summary>The <c>name=value</c> pairs of the response's cookies, ready for a <c>Cookie</c> header, or null when there are none.</summary>
    private static string? SessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers))
        {
            return null;
        }

        var pairs = headers
            .Select(header => header.Split(';', 2)[0].Trim())
            .Where(pair => pair.IndexOf('=', StringComparison.Ordinal) > 0 && !pair.EndsWith('='))
            .Take(MaxCookies)
            .ToList();
        var cookie = string.Join("; ", pairs);
        return cookie.Length is > 0 and <= MaxCookieLength ? cookie : null;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxBodyBytes)
        {
            throw new IOException("The controller's answer is too large.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                throw new IOException("The controller's answer is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        // Repeated keys would make the answer mean different things to different readers (and JsonObject throws on them).
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
        return document.RootElement.Clone();
    }
}
