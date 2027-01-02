using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Dock;

namespace HomePort.Web.Connect;

/// <summary>What HomePort may do after an exchange (C29 §7).</summary>
internal enum ExchangeResult
{
    /// <summary>SHIP answered with the registration. It isn't checked against what was asked yet.</summary>
    Granted,

    /// <summary>The call never reached SHIP, so the same code may be sent again.</summary>
    NotReached,

    /// <summary>SHIP said it's busy and the code is as it was: again after <see cref="ExchangeAnswer.RetryAfter"/>.</summary>
    Busy,

    /// <summary>The code is gone or what Allow was based on changed (<see cref="ExchangeAnswer.Word"/>): only a new Allow helps.</summary>
    Refused,

    /// <summary>The code was used before, which only happens when somebody else has it: SHIP revoked the secret.</summary>
    AlreadyUsed,

    /// <summary>No usable answer after the request was sent. It may have worked, so the code is never sent again.</summary>
    Lost,

    /// <summary>The two versions don't fit.</summary>
    Unfit,

    /// <summary>
    /// A <c>200</c> that isn't what the contract says (<see cref="ExchangeAnswer.Word"/> names the part), or a complete <c>200</c>
    /// or <c>400</c> in JSON that can't be read in full (<see cref="ShipExchange.Unreadable"/>): anything could be hidden in it.
    /// </summary>
    Mismatch,
}

/// <summary>SHIP's answer to an exchange. Never log it: it can hold the new secret.</summary>
internal sealed record ExchangeAnswer(ExchangeResult Result, string? Word = null)
{
    public TimeSpan RetryAfter { get; init; }

    public ShipRegistration? Registration { get; init; }

    public override string ToString() => $"ExchangeAnswer {{ {Result} {Word} }}";
}

/// <summary>HomePort's sign-in registration as SHIP answered it (C29 §5).</summary>
internal sealed record ShipRegistration(string ClientId, string Secret, IReadOnlyList<string> Scopes, bool People, bool FullApp)
{
    // The generated one would print the secret.
    public override string ToString() => $"ShipRegistration {{ ClientId = {ClientId} }}";
}

/// <summary>What one exchange sends and what the answer has to say (C29 §5).</summary>
/// <param name="Ship">SHIP's address: the one the admin typed and saw, never one from the return, the manifest or an answer.</param>
internal sealed record ExchangeRequest(string Ship, string Portal, string Code, string Verifier, bool People, string RedirectUri, string SignedOutUri, string LogoutUri)
{
    public override string ToString() => $"ExchangeRequest {{ Ship = {Ship} }}";
}

/// <summary>
/// HomePort's calls to SHIP's exchange (C29 §5): one POST over https to SHIP's own address, with the address rules and
/// certificate check of the Dock fetches, no redirects, no cookies, at most <see cref="MaxAnswer"/> bytes and
/// <see cref="Limit"/> in all. It's never repeated here: <see cref="ShipConnect"/> decides that by what this says.
/// </summary>
internal sealed class ShipExchange(DockFetchSettings settings, TimeProvider time)
{
    public const string Path = "/api/connect/v1/exchange";

    /// <summary>The word of an answer that came complete but can't be read in full.</summary>
    public const string Unreadable = "unreadable";

    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private const int MaxAnswer = 64 * 1024;

    // What SHIP asks for when it doesn't say how long to wait.
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(10);

    private static readonly string[] AllowedScopes = ["openid", "profile", "email", "groups"];

    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    /// <summary>Sends the code and the verifier, once.</summary>
    public async Task<ExchangeAnswer> SendAsync(ExchangeRequest request, CancellationToken cancellationToken)
    {
        var (status, answer, retryAfter, sent) = await CallAsync(request.Ship + Path,
            JsonSerializer.SerializeToUtf8Bytes(new { version = 1, code = request.Code, verifier = request.Verifier, portal = request.Portal }), cancellationToken);
        if (status is null)
        {
            return new(sent ? ExchangeResult.Lost : ExchangeResult.NotReached);
        }

        var (json, body) = (answer.IsJson, answer.IsJson ? Parse(answer.Bytes) : null);
        // Only these two can carry a success or already_used (C29 §6).
        if (json && body is null && status is (HttpStatusCode.OK or HttpStatusCode.BadRequest))
        {
            return status == HttpStatusCode.BadRequest && SaysAlreadyUsed(answer.Bytes) ? new(ExchangeResult.AlreadyUsed, "already_used") : new(ExchangeResult.Mismatch, Unreadable);
        }

        if (status == HttpStatusCode.OK)
        {
            return Read(body, request);
        }

        return (status, ErrorIn(body)) switch
        {
            (HttpStatusCode.TooManyRequests, "rate_limited") or (HttpStatusCode.ServiceUnavailable, "temporarily_unavailable") =>
                new(ExchangeResult.Busy) { RetryAfter = retryAfter },
            (HttpStatusCode.BadRequest, "already_used") => new(ExchangeResult.AlreadyUsed, "already_used"),
            (HttpStatusCode.BadRequest, "invalid_grant") => new(ExchangeResult.Refused, "invalid_grant"),
            (HttpStatusCode.Conflict, "changed") => new(ExchangeResult.Refused, "changed"),
            (HttpStatusCode.BadRequest, "invalid_request") => new(ExchangeResult.Unfit, "invalid_request"),
            (HttpStatusCode.BadRequest, "unsupported_version") => new(ExchangeResult.Unfit, "unsupported_version"),
            // Only SHIP's own 429 says the code is as it was; a proxy in between may have sent this one.
            (HttpStatusCode.TooManyRequests, _) => new(ExchangeResult.Lost),
            ({ } code, _) when (int)code is >= 400 and < 500 => new(ExchangeResult.Unfit, $"status {Number((int)code)}"),
            ({ } code, _) when (int)code is > 200 and < 300 => new(ExchangeResult.Unfit, $"status {Number((int)code)}"),
            _ => new(ExchangeResult.Lost),
        };
    }

    /// <summary>Checks a <c>200</c> against what was asked (C29 §5). The first part that differs is named, never its value.</summary>
    private static ExchangeAnswer Read(JsonElement? body, ExchangeRequest asked)
    {
        if (body is not { ValueKind: JsonValueKind.Object } answer)
        {
            return Wrong("type");
        }

        if (!answer.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
        {
            return Wrong("version");
        }

        if (Text(answer, "issuer") != asked.Ship)
        {
            return Wrong("issuer");
        }

        if (Text(answer, "portal") != asked.Portal)
        {
            return Wrong("portal");
        }

        if (!answer.TryGetProperty("client", out var client) || client.ValueKind != JsonValueKind.Object)
        {
            return Wrong("client");
        }

        foreach (var (name, expected) in new[] { ("redirectUri", asked.RedirectUri), ("signedOutUri", asked.SignedOutUri), ("backChannelLogoutUri", asked.LogoutUri) })
        {
            if (Text(client, name) != expected)
            {
                return Wrong("client." + name);
            }
        }

        if (!answer.TryGetProperty("scopes", out var list) || list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(s => s.ValueKind != JsonValueKind.String))
        {
            return Wrong("scopes");
        }

        var scopes = list.EnumerateArray().Select(s => s.GetString()!).Distinct(StringComparer.Ordinal).ToList();
        if (!scopes.Contains("openid") || scopes.Except(AllowedScopes, StringComparer.Ordinal).Any())
        {
            return Wrong("scopes");
        }

        if (!answer.TryGetProperty("people", out var people) || people.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            (people.ValueKind == JsonValueKind.True && !asked.People))
        {
            return Wrong("people");
        }

        if (Text(client, "id") is not { Length: > 0 and <= 200 } id || id != id.Trim() || id.Any(char.IsControl))
        {
            return Wrong("client.id");
        }

        // One that looks like the mask the settings pages use would be taken for "keep the old one".
        if (Text(client, "secret") is not { Length: > 0 and <= 4096 } secret || secret.Any(c => c is <= ' ' or '\x7f') || HomePort.Data.SecretStore.IsMasked(secret))
        {
            return Wrong("client.secret");
        }

        return new(ExchangeResult.Granted)
        {
            Registration = new(id, secret, [.. AllowedScopes.Where(scopes.Contains)], people.ValueKind == JsonValueKind.True,
                answer.TryGetProperty("fullApp", out var full) && full.ValueKind == JsonValueKind.True),
        };

        static ExchangeAnswer Wrong(string part) => new(ExchangeResult.Mismatch, part);
    }

    /// <summary>The error word of SHIP's refusal; its other members don't matter. Null when there's none: then it isn't SHIP's own body (C29 §7).</summary>
    private static string? ErrorIn(JsonElement? body) =>
        body is { ValueKind: JsonValueKind.Object } answer ? Text(answer, "error") : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Whether a refusal that can't be read in full still says <c>already_used</c> in an <c>error</c> of its own, as far as it can be read.</summary>
    private static bool SaysAlreadyUsed(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxAnswer });
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && Is(reader, "error") && reader.Read() &&
                    reader.TokenType == JsonTokenType.String && Is(reader, "already_used"))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Broken from here on.
        }

        return false;

        static bool Is(Utf8JsonReader at, string text)
        {
            try
            {
                return at.ValueTextEquals(text);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// One request. No status when there was no complete answer, or one bigger than <see cref="MaxAnswer"/>; <c>Sent</c> then says
    /// whether any of the body may have gone out. Nothing in here looks at what the answer says: that must never pass for a lost one.
    /// </summary>
    private async Task<(HttpStatusCode? Status, (bool IsJson, byte[] Bytes) Answer, TimeSpan RetryAfter, bool Sent)> CallAsync(string url, byte[] json, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(Limit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        using var http = new HttpClient(settings.CreateHandler(false, () => { })) { Timeout = Timeout.InfiniteTimeSpan };
        using var body = new OnceContent(json);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = body,
            // Over HTTP/2 a server may refuse a stream so that the client sends it again by itself.
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.UserAgent.ParseAdd("HomePort");
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, both.Token);
            return await DockFetch.ReadAsync(response, MaxAnswer, both.Token) is { } bytes
                ? (response.StatusCode, (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase), bytes), Wait(response.Headers.RetryAfter), true)
                : (null, default, default, true);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException ||
                                          (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, default, default, body.Started);
        }
    }

    /// <summary>The answer, or null when any part of it can't be read, one that wouldn't matter included.</summary>
    private static JsonElement? Parse(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, Strict);
            ReadAll(document.RootElement);
            return document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, a member twice, nested too deep, or half a character.
            return null;
        }

        // Parsing alone lets half a character in a text through.
        static void ReadAll(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                _ = element.GetString();
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    ReadAll(item);
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in element.EnumerateObject())
                {
                    _ = member.Name;
                    ReadAll(member.Value);
                }
            }
        }
    }

    // C29 has SHIP send seconds.
    private static TimeSpan Wait(RetryConditionHeaderValue? header) =>
        header?.Delta is { } delta ? (delta < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delta) : DefaultWait;

    private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A body that goes out once: an HTTP client that wants to repeat the request by itself can't.</summary>
    private sealed class OnceContent : HttpContent
    {
        private readonly byte[] _json;
        private int _started;

        public OnceContent(byte[] json)
        {
            _json = json;
            Headers.ContentType = new("application/json");
        }

        /// <summary>Whether the client got to the body. Before that there was no connection, so SHIP can't have seen the code.</summary>
        public bool Started => Volatile.Read(ref _started) != 0;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Interlocked.Exchange(ref _started, 1) == 0
                ? stream.WriteAsync(_json, cancellationToken).AsTask()
                : throw new InvalidOperationException("The code is only sent once.");

        protected override bool TryComputeLength(out long length)
        {
            length = _json.Length;
            return true;
        }
    }
}
