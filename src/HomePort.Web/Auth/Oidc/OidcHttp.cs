using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;

namespace HomePort.Web.Auth.Oidc;

/// <summary>The parts of an OpenID Provider's discovery document HomePort uses.</summary>
internal sealed record OidcDiscovery(
    [property: JsonPropertyName("issuer")] string? Issuer,
    [property: JsonPropertyName("authorization_endpoint")] string? AuthorizationEndpoint,
    [property: JsonPropertyName("token_endpoint")] string? TokenEndpoint,
    [property: JsonPropertyName("userinfo_endpoint")] string? UserinfoEndpoint,
    [property: JsonPropertyName("jwks_uri")] string? JwksUri,
    [property: JsonPropertyName("end_session_endpoint")] string? EndSessionEndpoint)
{
    /// <summary>The <c>acr</c> values the provider says it can be asked for; null when it doesn't say.</summary>
    [JsonPropertyName("acr_values_supported")]
    public IReadOnlyList<string>? AcrValuesSupported { get; init; }

    /// <summary>The <c>prompt</c> values the provider accepts (OpenID Connect Prompt Create 1.0); null when it doesn't say.</summary>
    [JsonPropertyName("prompt_values_supported")]
    public IReadOnlyList<string>? PromptValuesSupported { get; init; }

    /// <summary>Whether the provider reads the <c>claims</c> request parameter (OpenID Connect Core §5.5).</summary>
    [JsonPropertyName("claims_parameter_supported")]
    public bool? ClaimsParameterSupported { get; init; }

    /// <summary>Whether <c>prompt=<paramref name="value"/></c> may be sent: the provider lists it, or lists nothing.</summary>
    public bool SupportsPrompt(string value) => PromptValuesSupported is null || PromptValuesSupported.Contains(value, StringComparer.Ordinal);

    [JsonPropertyName("backchannel_logout_supported")]
    public bool? BackChannelLogoutSupported { get; init; }

    [JsonPropertyName("frontchannel_logout_supported")]
    public bool? FrontChannelLogoutSupported { get; init; }

    /// <summary>The first field sign-in needs that the document lacks, or null when it has them all.</summary>
    public string? MissingField() =>
        string.IsNullOrWhiteSpace(AuthorizationEndpoint) ? "authorization_endpoint"
        : string.IsNullOrWhiteSpace(TokenEndpoint) ? "token_endpoint"
        : string.IsNullOrWhiteSpace(Issuer) ? "issuer"
        : string.IsNullOrWhiteSpace(JwksUri) ? "jwks_uri"
        : null;

    /// <summary>The first endpoint the browser or HomePort would use that isn't HTTPS (or http on loopback), or null.</summary>
    public string? InsecureField() =>
        new[] { ("authorization_endpoint", AuthorizationEndpoint), ("token_endpoint", TokenEndpoint), ("jwks_uri", JwksUri), ("userinfo_endpoint", UserinfoEndpoint) }
            .FirstOrDefault(field => !string.IsNullOrWhiteSpace(field.Item2) && !OidcHttp.IsSecureUrl(field.Item2)).Item1;
}

/// <summary>A provider set up in a way HomePort refuses to use. The message says what to fix.</summary>
internal class OidcConfigurationException(string message) : InvalidOperationException(message)
{
    /// <summary>The provider answers, but its discovery document has no <paramref name="field"/>.</summary>
    public static OidcConfigurationException Missing(string field) => new($"The provider's discovery document is missing {field}.");
}

/// <summary>The discovery document names another issuer than the one that was asked for.</summary>
internal sealed class OidcOtherIssuerException() : OidcConfigurationException("The discovery document is another provider's.");

/// <summary>What the token endpoint returned. Never log it.</summary>
internal sealed record OidcTokens(string IdToken, string? AccessToken)
{
    public override string ToString() => "OidcTokens { *** }";
}

/// <summary>
/// HomePort's calls to identity providers and Microsoft Graph: discovery, signing keys, token exchange, userinfo and
/// Entra group overage. Discovery documents and keys are cached for an hour.
/// </summary>
internal sealed partial class OidcHttp(HttpClient http, IMemoryCache cache, ILogger<OidcHttp> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(1);

    // After a failed read the same address isn't asked again for this long: anyone can post to the logout endpoint, and
    // a provider that's down mustn't get a request from HomePort for each one.
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(15);
    private const string GraphBase = "https://graph.microsoft.com/";
    private const int MaxGraphPages = 10;

    public const string HttpsOnly = "(http is only allowed for localhost)";

    /// <summary>
    /// True for an absolute https URL, or http to this machine (localhost, 127.0.0.1, ::1) for testing. Tokens and the
    /// client secret travel to these addresses, so nothing else is accepted.
    /// </summary>
    public static bool IsSecureUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.HasValidHost() &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>
    /// Throws <see cref="OidcConfigurationException"/> when the URL or an endpoint the document names isn't HTTPS, and
    /// <see cref="HttpRequestException"/> or <see cref="JsonException"/> when the document can't be read.
    /// </summary>
    /// <param name="issuer">Whose document it has to be, or <see cref="OidcOtherIssuerException"/>; null takes any.</param>
    /// <param name="read">Gets the document instead of this client, which goes wherever an Admin's address leads; throws the same.</param>
    public async Task<OidcDiscovery> GetDiscoveryAsync(string url, bool fresh, CancellationToken cancellationToken, string? issuer = null,
        Func<string, CancellationToken, Task<OidcDiscovery?>>? read = null)
    {
        if (!IsSecureUrl(url))
        {
            throw new OidcConfigurationException($"The discovery URL must be an https address {HttpsOnly}.");
        }

        var key = DiscoveryKey(url);
        if (!fresh && cache.TryGetValue(key, out OidcDiscovery? cached) && cached is not null)
        {
            return cached;
        }

        var discovery = await FetchAsync(
                url, fresh, () => read is not null ? read(url, cancellationToken) : http.GetFromJsonAsync<OidcDiscovery>(url, cancellationToken), cancellationToken)
            ?? throw new JsonException("The discovery document is empty.");
        // Before anything else about it: whose it is counts more than what's wrong with it.
        if (issuer is not null && discovery.Issuer != issuer)
        {
            throw new OidcOtherIssuerException();
        }

        if (discovery.InsecureField() is { } insecure)
        {
            throw new OidcConfigurationException($"The discovery document's {insecure} must be an https address {HttpsOnly}.");
        }

        // One nobody can sign in with is read again soon, so fixing it at the provider helps, but not for every request.
        cache.Set(key, discovery, discovery.MissingField() is null ? CacheFor : RetryAfterFailure);
        return discovery;
    }

    /// <summary>
    /// The discovery document sign-in currently uses for <paramref name="url"/> (the one <see cref="GetDiscoveryAsync"/>
    /// cached), without fetching anything; null when there is none.
    /// </summary>
    public static OidcDiscovery? CachedDiscovery(IMemoryCache cache, string url) =>
        cache.TryGetValue(DiscoveryKey(url), out OidcDiscovery? cached) ? cached : null;

    internal static (string, string) DiscoveryKey(string url) => ("oidc-discovery", url);

    public async Task<IList<SecurityKey>> GetSigningKeysAsync(string jwksUri, bool fresh, CancellationToken cancellationToken)
    {
        // Reading the keys again (a token names a key HomePort hasn't seen) happens at most once a minute per key list
        // after a read that worked, and FetchAsync's backoff spaces out reads that fail: anyone can post a token to the
        // logout endpoint, and the provider mustn't see HomePort hammering it.
        if (fresh && cache.TryGetValue(("oidc-jwks-refreshed", jwksUri), out _))
        {
            fresh = false;
        }

        if (!fresh && cache.TryGetValue(("oidc-jwks", jwksUri), out IList<SecurityKey>? cached) && cached is not null)
        {
            return cached;
        }

        RequireSecure(jwksUri, "jwks_uri");
        // One read at a time per key list, shared by everyone who needs it meanwhile and never cancelled by one of them
        // giving up (HttpClient's timeout still bounds it). Lazy, so the read only starts once the cache holds it.
        var reading = cache.GetOrCreate(("oidc-jwks-reading", jwksUri), entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Timeout + TimeSpan.FromSeconds(5);
            Lazy<Task<IList<SecurityKey>>> lazy = null!;
            lazy = new(() => ReadKeysAsync(jwksUri, fresh, lazy));
            return lazy;
        })!;
        return await reading.Value.WaitAsync(cancellationToken);
    }

    private async Task<IList<SecurityKey>> ReadKeysAsync(string jwksUri, bool fresh, Lazy<Task<IList<SecurityKey>>> self)
    {
        try
        {
            var keys = await FetchAsync(
                jwksUri, false, async () => new JsonWebKeySet(await http.GetStringAsync(jwksUri, CancellationToken.None)).GetSigningKeys(), CancellationToken.None);
            cache.Set(("oidc-jwks", jwksUri), keys, CacheFor);
            if (fresh)
            {
                cache.Set(("oidc-jwks-refreshed", jwksUri), true, MinRefreshInterval);
            }

            return keys;
        }
        finally
        {
            // Only this read's entry: two callers that both missed the cache each store and run their own.
            if (cache.TryGetValue(("oidc-jwks-reading", jwksUri), out Lazy<Task<IList<SecurityKey>>>? current) && ReferenceEquals(current, self))
            {
                cache.Remove(("oidc-jwks-reading", jwksUri));
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="fetch"/> for <paramref name="url"/> unless a read of it failed within <see cref="RetryAfterFailure"/>
    /// (then throws <see cref="HttpRequestException"/> at once), and remembers a failure. <paramref name="always"/> (an
    /// admin's explicit test) skips the wait.
    /// </summary>
    private async Task<T> FetchAsync<T>(string url, bool always, Func<Task<T>> fetch, CancellationToken cancellationToken)
    {
        var failed = ("oidc-fetch-failed", url);
        if (!always && cache.TryGetValue(failed, out _))
        {
            throw new HttpRequestException($"Reading {url} failed moments ago; HomePort tries again shortly.");
        }

        try
        {
            return await fetch();
        }
        // ArgumentException: a key list that isn't one (a maintenance page answered with 200).
        catch (Exception exception) when (exception is HttpRequestException or JsonException or ArgumentException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            cache.Set(failed, true, RetryAfterFailure);
            throw;
        }
    }

    /// <summary>The keys the provider publishes right now, read fresh (for the admin page; sign-in keeps using its cache until it needs another key).</summary>
    public async Task<IReadOnlyList<OidcPublishedKey>> GetPublishedKeysAsync(string jwksUri, CancellationToken cancellationToken)
    {
        RequireSecure(jwksUri, "jwks_uri");
        return OidcKeyPins.Describe(await http.GetStringAsync(jwksUri, cancellationToken));
    }

    /// <summary>A token endpoint's own word that it refuses the client or its secret (RFC 6749 §5.2), and not a proxy's 401 or a server in trouble.</summary>
    public static bool IsClientRefusal(HttpStatusCode status, string? error) =>
        error == "invalid_client" && status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized;

    /// <summary>Redeems the authorization code. Failures become a readable <see cref="OidcSignInException"/>.</summary>
    /// <param name="who">Who the provider is, asked only when something goes wrong.</param>
    public async Task<OidcTokens> ExchangeCodeAsync(string tokenEndpoint, IEnumerable<KeyValuePair<string, string>> form, bool usesCertificate, Func<Task<OidcSender>> who, CancellationToken cancellationToken)
    {
        RequireSecure(tokenEndpoint, "token_endpoint");
        HttpResponseMessage response;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            response = await http.PostAsync(tokenEndpoint, content, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "token endpoint");
            throw OidcErrors.NoAnswer(exception, await who());
        }

        using (response)
        {
            var body = await ReadJsonAsync(response, cancellationToken);
            // Without an error or any token, a 200 says nothing either.
            if (!response.IsSuccessStatusCode || body is not { ValueKind: JsonValueKind.Object } json ||
                (string.IsNullOrEmpty(StringOf(json, "id_token")) && string.IsNullOrEmpty(StringOf(json, "access_token"))))
            {
                var error = body is { ValueKind: JsonValueKind.Object } e ? e : default;
                var code = StringOf(error, "error");
                var description = StringOf(error, "error_description");
                // The provider having trouble is worth trying again later (a re-check keeps the session meanwhile); an answer
                // that isn't JSON at all is a maintenance or proxy page, not the provider's verdict.
                var trouble = (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests ||
                              body is not { ValueKind: JsonValueKind.Object };
                var refused = OidcErrors.Answered(OidcErrorPlace.Token, await who(), code, description, CodesOf(error), usesCertificate, trouble);
                refused.ClientRefused = IsClientRefusal(response.StatusCode, code);
                throw refused;
            }

            var idToken = StringOf(json, "id_token");
            if (string.IsNullOrEmpty(idToken))
            {
                throw new OidcSignInException($"{(await who()).Name} sent no ID token, so HomePort can't tell who you are. Ask an Admin to check that the scopes in the single sign-on settings include openid.") { Kind = OidcErrorKind.SetUp };
            }

            return new OidcTokens(idToken, StringOf(json, "access_token"));
        }
    }

    /// <summary>The userinfo claims, or null when the endpoint can't be read.</summary>
    public async Task<JsonElement?> GetUserInfoAsync(string endpoint, string accessToken, CancellationToken cancellationToken)
    {
        RequireSecure(endpoint, "userinfo_endpoint");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogUserInfoFailed(logger, (int)response.StatusCode);
                return null;
            }

            return await ReadJsonAsync(response, cancellationToken) is { ValueKind: JsonValueKind.Object } json ? json : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "userinfo endpoint");
            return null;
        }
    }

    /// <summary>
    /// The ids and display names of every group the signed-in Entra user belongs to, directly or not, read from Graph
    /// with their access token (needs <c>GroupMember.Read.All</c>). Null unless every page was read: a partial list
    /// could map someone to the wrong group, so a refusal, an unreadable page, a link away from Graph or running into
    /// the page limit all count as failure.
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetEntraGroupsAsync(string accessToken, CancellationToken cancellationToken)
    {
        var groups = new List<string>();
        // Casting to microsoft.graph.group is an advanced query: Graph wants $count=true and ConsistencyLevel: eventual.
        string? next = GraphBase + "v1.0/me/transitiveMemberOf/microsoft.graph.group?$count=true&$select=id,displayName&$top=999";
        try
        {
            for (var page = 0; page < MaxGraphPages && next is not null; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Headers.Add("ConsistencyLevel", "eventual");
                using var response = await http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    LogGraphFailed(logger, (int)response.StatusCode);
                    return null;
                }

                if (await ReadJsonAsync(response, cancellationToken) is not { ValueKind: JsonValueKind.Object } json ||
                    !json.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                {
                    LogGraphIncomplete(logger, "an unreadable page");
                    return null;
                }

                foreach (var group in values.EnumerateArray())
                {
                    groups.AddRange(new[] { StringOf(group, "id"), StringOf(group, "displayName") }.OfType<string>().Where(v => v.Length > 0));
                }

                next = StringOf(json, "@odata.nextLink");
                // The token only ever goes back to Graph itself.
                if (next is not null && !next.StartsWith(GraphBase, StringComparison.Ordinal))
                {
                    LogGraphIncomplete(logger, "a next page outside Microsoft Graph");
                    return null;
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "Microsoft Graph");
            return null;
        }

        if (next is not null)
        {
            LogGraphIncomplete(logger, $"more than {MaxGraphPages} pages");
            return null;
        }

        return groups;
    }

    /// <summary>
    /// The signed-in Entra user's <c>otherMails</c> from Graph's <c>/me</c> (needs only <c>User.Read</c>), or null when
    /// Graph refuses or answers something unreadable.
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetEntraOtherMailsAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GraphBase + "v1.0/me?$select=otherMails");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogGraphProfileFailed(logger, (int)response.StatusCode);
                return null;
            }

            return await ReadJsonAsync(response, cancellationToken) is { ValueKind: JsonValueKind.Object } json &&
                   json.TryGetProperty("otherMails", out var mails) && mails.ValueKind == JsonValueKind.Array
                ? [.. mails.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!)]
                : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "Microsoft Graph");
            return null;
        }
    }
    // Discovery already refuses these; this keeps a token from ever going to a plain http address.
    private static void RequireSecure(string url, string field)
    {
        if (!IsSecureUrl(url))
        {
            throw new OidcSignInException($"The identity provider's {field} must be an https address {HttpsOnly}.");
        }
    }

    internal static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static List<long> CodesOf(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error_codes", out var codes) && codes.ValueKind == JsonValueKind.Array
            ? [.. codes.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out _)).Select(c => c.GetInt64())]
            : [];

    private static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0)
            {
                return null;
            }

            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 400, Level = LogLevel.Warning, Message = "OIDC: the {Endpoint} couldn't be reached")]
    private static partial void LogUnreachable(ILogger logger, Exception exception, string endpoint);

    [LoggerMessage(EventId = 401, Level = LogLevel.Warning, Message = "OIDC: the userinfo endpoint answered {Status}; using the ID token's claims only")]
    private static partial void LogUserInfoFailed(ILogger logger, int status);

    [LoggerMessage(EventId = 403, Level = LogLevel.Warning, Message = "OIDC: group membership from Microsoft Graph is incomplete ({Reason}); not signing in on a partial list")]
    private static partial void LogGraphIncomplete(ILogger logger, string reason);

    [LoggerMessage(EventId = 402, Level = LogLevel.Warning, Message = "OIDC: Microsoft Graph answered {Status} when reading group membership (does the app have GroupMember.Read.All?)")]
    private static partial void LogGraphFailed(ILogger logger, int status);

    [LoggerMessage(EventId = 404, Level = LogLevel.Warning, Message = "OIDC: Microsoft Graph answered {Status} when reading otherMails (does the sign-in still ask for User.Read?); other email addresses stay as they were")]
    private static partial void LogGraphProfileFailed(ILogger logger, int status);
}
