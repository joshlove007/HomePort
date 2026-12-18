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
    /// <summary>The first field sign-in needs that the document lacks, or null when it has them all.</summary>
    public string? MissingField() =>
        string.IsNullOrWhiteSpace(AuthorizationEndpoint) ? "authorization_endpoint"
        : string.IsNullOrWhiteSpace(TokenEndpoint) ? "token_endpoint"
        : string.IsNullOrWhiteSpace(Issuer) ? "issuer"
        : string.IsNullOrWhiteSpace(JwksUri) ? "jwks_uri"
        : null;
}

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
    private const string GraphBase = "https://graph.microsoft.com/";
    private const int MaxGraphPages = 10;

    /// <summary>Throws <see cref="HttpRequestException"/> or <see cref="JsonException"/> when the document can't be read.</summary>
    public async Task<OidcDiscovery> GetDiscoveryAsync(string url, bool fresh, CancellationToken cancellationToken)
    {
        var key = ("oidc-discovery", url);
        if (!fresh && cache.TryGetValue(key, out OidcDiscovery? cached) && cached is not null)
        {
            return cached;
        }

        var discovery = await http.GetFromJsonAsync<OidcDiscovery>(url, cancellationToken)
            ?? throw new JsonException("The discovery document is empty.");
        cache.Set(key, discovery, CacheFor);
        return discovery;
    }

    public async Task<IList<SecurityKey>> GetSigningKeysAsync(string jwksUri, bool fresh, CancellationToken cancellationToken)
    {
        var key = ("oidc-jwks", jwksUri);
        if (!fresh && cache.TryGetValue(key, out IList<SecurityKey>? cached) && cached is not null)
        {
            return cached;
        }

        var json = await http.GetStringAsync(jwksUri, cancellationToken);
        var keys = new JsonWebKeySet(json).GetSigningKeys();
        cache.Set(key, keys, CacheFor);
        return keys;
    }

    /// <summary>Redeems the authorization code. Failures become a readable <see cref="OidcSignInException"/>.</summary>
    public async Task<OidcTokens> ExchangeCodeAsync(string tokenEndpoint, IEnumerable<KeyValuePair<string, string>> form, bool usesCertificate, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            response = await http.PostAsync(tokenEndpoint, content, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "token endpoint");
            throw new OidcSignInException("Failed to exchange authorization code. The identity provider couldn't be reached.");
        }

        using (response)
        {
            var body = await ReadJsonAsync(response, cancellationToken);
            if (!response.IsSuccessStatusCode || body is not { ValueKind: JsonValueKind.Object } json)
            {
                var error = body is { ValueKind: JsonValueKind.Object } e ? e : default;
                throw new OidcSignInException(OidcErrors.ForTokenError(
                    StringOf(error, "error"),
                    StringOf(error, "error_description"),
                    CodesOf(error),
                    usesCertificate));
            }

            var idToken = StringOf(json, "id_token");
            if (string.IsNullOrEmpty(idToken))
            {
                throw new OidcSignInException("Failed to exchange authorization code. The identity provider sent no ID token (is the openid scope set?).");
            }

            return new OidcTokens(idToken, StringOf(json, "access_token"));
        }
    }

    /// <summary>The userinfo claims, or null when the endpoint can't be read.</summary>
    public async Task<JsonElement?> GetUserInfoAsync(string endpoint, string accessToken, CancellationToken cancellationToken)
    {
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
    /// with their access token (needs <c>GroupMember.Read.All</c>). Empty when Graph refuses or can't be reached.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetEntraGroupsAsync(string accessToken, CancellationToken cancellationToken)
    {
        var groups = new List<string>();
        string? next = GraphBase + "v1.0/me/transitiveMemberOf/microsoft.graph.group?$select=id,displayName&$top=999";
        try
        {
            for (var page = 0; page < MaxGraphPages && next is not null; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, next);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var response = await http.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    LogGraphFailed(logger, (int)response.StatusCode);
                    break;
                }

                if (await ReadJsonAsync(response, cancellationToken) is not { ValueKind: JsonValueKind.Object } json)
                {
                    break;
                }

                if (json.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
                {
                    foreach (var group in values.EnumerateArray())
                    {
                        groups.AddRange(new[] { StringOf(group, "id"), StringOf(group, "displayName") }.OfType<string>().Where(v => v.Length > 0));
                    }
                }

                // The token only ever goes back to Graph itself.
                next = StringOf(json, "@odata.nextLink") is { } link && link.StartsWith(GraphBase, StringComparison.Ordinal) ? link : null;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, exception, "Microsoft Graph");
        }

        return groups;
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

    [LoggerMessage(EventId = 402, Level = LogLevel.Warning, Message = "OIDC: Microsoft Graph answered {Status} when reading group membership (does the app have GroupMember.Read.All?)")]
    private static partial void LogGraphFailed(ILogger logger, int status);
}
