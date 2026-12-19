using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HomePort.Integrations.Trakt;

/// <summary>A Trakt account's tokens, as the token endpoint gives them.</summary>
public sealed record TraktTokens(string AccessToken, string RefreshToken, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => $"TraktTokens {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>What the token endpoint answered: its status and, when it issued them, the tokens.</summary>
public sealed record TraktTokenAnswer(HttpStatusCode Status, TraktTokens? Tokens);

/// <summary>
/// Trakt's API v2, from its public documentation (trakt.docs.apiary.io): every call sends <c>trakt-api-version: 2</c> and
/// the app's client id as <c>trakt-api-key</c>; account calls add <c>Authorization: Bearer &lt;access token&gt;</c>.
/// <c>GET calendars/my/shows|movies/&lt;start date&gt;/&lt;days&gt;</c> is the account's calendar (at most
/// <see cref="MaxCalendarDays"/> days a call), <c>GET users/settings</c> names the account (the connection test), and
/// <c>POST oauth/token</c> swaps an authorization code or a refresh token for new tokens. Tokens and the client secret
/// only go in headers and bodies, never in a URL.
/// </summary>
public sealed class TraktClient(HttpClient http)
{
    public const string ApiBase = "https://api.trakt.tv";

    public const string AuthorizeUrl = "https://trakt.tv/oauth/authorize";

    /// <summary>The most days one calendar call covers.</summary>
    public const int MaxCalendarDays = 31;

    public const int MaxResponseBytes = 8 * 1024 * 1024;

    private const int MaxTokenBytes = 64 * 1024;

    /// <summary>The account's <paramref name="kind"/> (<c>shows</c> or <c>movies</c>) from <paramref name="start"/>, for <paramref name="days"/> days.</summary>
    public Task<JsonAnswer> GetCalendarAsync(string kind, string clientId, string accessToken, DateOnly start, int days, CancellationToken cancellationToken)
    {
        if (kind is not ("shows" or "movies"))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var path = $"calendars/my/{kind}/{start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}/{Math.Clamp(days, 1, MaxCalendarDays).ToString(CultureInfo.InvariantCulture)}";
        return GetAsync(path, clientId, accessToken, cancellationToken);
    }

    public Task<JsonAnswer> GetUserSettingsAsync(string clientId, string accessToken, CancellationToken cancellationToken) =>
        GetAsync("users/settings", clientId, accessToken, cancellationToken);

    /// <summary>Swaps the code from the authorize redirect for tokens.</summary>
    public Task<TraktTokenAnswer> ExchangeCodeAsync(string clientId, string clientSecret, string code, string redirectUri, CancellationToken cancellationToken) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        }, cancellationToken);

    /// <summary>Renews the tokens; Trakt then replaces the refresh token too.</summary>
    public Task<TraktTokenAnswer> RefreshAsync(string clientId, string clientSecret, string refreshToken, string redirectUri, CancellationToken cancellationToken) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "refresh_token",
        }, cancellationToken);

    /// <summary>Text that can go in a header as it is: printable ASCII without spaces.</summary>
    public static bool IsUsable(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 512 && value.All(c => c is > ' ' and < (char)127);

    private async Task<JsonAnswer> GetAsync(string path, string clientId, string accessToken, CancellationToken cancellationToken)
    {
        if (!IsUsable(clientId) || !IsUsable(accessToken))
        {
            return new JsonAnswer(HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        AddHeaders(request, clientId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await CappedJson.SendAsync(http, request, MaxResponseBytes, cancellationToken);
    }

    private async Task<TraktTokenAnswer> TokenAsync(Dictionary<string, string> body, CancellationToken cancellationToken)
    {
        if (!IsUsable(body["client_id"]) || body.Values.Any(string.IsNullOrEmpty))
        {
            return new TraktTokenAnswer(HttpStatusCode.Unauthorized, null);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("oauth/token", UriKind.Relative)) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        AddHeaders(request, body["client_id"]);
        var answer = await CappedJson.SendAsync(http, request, MaxTokenBytes, cancellationToken);
        return new TraktTokenAnswer(answer.Status, answer.Body is { } json ? Tokens(json) : null);
    }

    private static void AddHeaders(HttpRequestMessage request, string clientId)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("trakt-api-version", "2");
        request.Headers.TryAddWithoutValidation("trakt-api-key", clientId);
    }

    /// <summary>The tokens in a token answer; null when either is missing or couldn't go in a header.</summary>
    internal static TraktTokens? Tokens(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object ||
            Text(json, "access_token") is not { } access || Text(json, "refresh_token") is not { } refresh || !IsUsable(access) || !IsUsable(refresh))
        {
            return null;
        }

        DateTimeOffset? expires = null;
        if (Whole(json, "created_at") is { } created && Whole(json, "expires_in") is { } lifetime && created > 0 && lifetime > 0 && created + lifetime < 253_402_300_799)
        {
            expires = DateTimeOffset.FromUnixTimeSeconds(created + lifetime);
        }

        return new TraktTokens(access, refresh, expires);
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Whole(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
