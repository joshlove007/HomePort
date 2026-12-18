using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Integrations.Seerr;

/// <summary>
/// The Seerr (or Overseerr) server for a sign-in or test, the browser's address, the API key when a call needs one, and
/// that exchange's own CSRF state. Make a new caller for every sign-in so nothing is shared between people.
/// </summary>
public sealed record SeerrCaller(Uri BaseUrl, string? ClientIp = null, string? ApiKey = null)
{
    public SeerrCsrf Csrf { get; init; } = new();

    /// <summary>
    /// The Seerr account (its numeric id) an API-key call acts as, sent as <c>X-API-User</c>; Seerr then applies that
    /// account's permissions, quotas and auto-approval. Null acts as Seerr's first (admin) account.
    /// </summary>
    public int? ActAsUserId { get; init; }

    public override string ToString() => $"SeerrCaller {{ BaseUrl = {BaseUrl} }}";
}

/// <summary>
/// Seerr's optional CSRF protection (its "CSRF protection" network setting) for one exchange: when it is on, every
/// answer carries a <c>_csrf</c> cookie (the secret) and an <c>XSRF-TOKEN</c> cookie, and a POST must send the first back
/// as a cookie and the second, URL-decoded, as the <c>X-XSRF-TOKEN</c> header. Never shared between sign-ins or logged.
/// </summary>
public sealed class SeerrCsrf
{
    public const string SecretCookie = "_csrf";
    public const string TokenCookie = "XSRF-TOKEN";
    public const string TokenHeader = "X-XSRF-TOKEN";

    /// <summary>The <c>_csrf</c> value exactly as Seerr sent it (still encoded), to send back as a cookie.</summary>
    internal string? Secret { get; set; }

    /// <summary>The decoded <c>XSRF-TOKEN</c> value, for the header.</summary>
    internal string? Token { get; set; }

    public bool HasToken => Secret is not null && Token is not null;

    public override string ToString() => "SeerrCsrf { *** }";
}

/// <summary>Seerr's session cookie value (<c>connect.sid</c>, URL-decoded). A credential: never log it.</summary>
public sealed record SeerrSession(string ConnectSid)
{
    public override string ToString() => "SeerrSession { *** }";
}

/// <summary>A Quick Connect request Seerr started at its Jellyfin server. The secret is a credential: never log it.</summary>
public sealed record SeerrQuickConnect(
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("secret")] string? Secret)
{
    public override string ToString() => "SeerrQuickConnect { *** }";
}

public sealed record SeerrStatus([property: JsonPropertyName("version")] string? Version);

/// <summary>What Seerr's public settings say about its setup: the media server it uses and whether setup is finished.</summary>
public sealed record SeerrPublicSettings(int? MediaServerType, bool Initialized)
{
    /// <summary>Set up with Plex, so its Plex sign-in finds existing people (before setup it would make the first one its admin).</summary>
    public bool UsesPlex => Initialized && MediaServerType == SeerrClient.PlexServer;
}

/// <summary>
/// The parts of Seerr's API (<c>/api/v1</c>, from Seerr's public OpenAPI description) HomePort uses to sign people in
/// and to test the connection. Sign-in answers carry the session in a <c>connect.sid</c> cookie, which is returned as a
/// <see cref="SeerrSession"/>. Non-success answers throw <see cref="IntegrationException"/>; transport problems
/// <see cref="HttpRequestException"/>.
/// </summary>
public sealed partial class SeerrClient(HttpClient http)
{
    public const string App = "Seerr";
    public const string SessionCookie = "connect.sid";

    /// <summary>Seerr's <c>mediaServerType</c> for Plex, Jellyfin and Emby.</summary>
    public const int PlexServer = 1;
    public const int JellyfinServer = 2;
    public const int EmbyServer = 3;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public const int MaxResponseBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Seerr's public settings: <c>mediaServerType</c> (1 Plex, 2 Jellyfin, 3 Emby; null when it doesn't say) and
    /// <c>initialized</c> (false unless it says true).
    /// </summary>
    public async Task<SeerrPublicSettings> GetPublicSettingsAsync(SeerrCaller caller, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Get, "settings/public", null, cancellationToken);
        var settings = await ReadAsync<JsonElement>(response, "GET /api/v1/settings/public", cancellationToken);
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return new SeerrPublicSettings(null, false);
        }

        int? type = settings.TryGetProperty("mediaServerType", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;
        var initialized = settings.TryGetProperty("initialized", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new SeerrPublicSettings(type, initialized);
    }

    public Task<SeerrSession> SignInLocalAsync(SeerrCaller caller, string email, string password, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/local", new { email, password }, cancellationToken);

    public Task<SeerrSession> SignInJellyfinAsync(SeerrCaller caller, string username, string password, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/jellyfin", new { username, password }, cancellationToken);

    /// <summary>
    /// Seerr's Plex sign-in with the person's own Plex token, which Seerr checks with plex.tv. Only call it for a Seerr
    /// that <see cref="SeerrPublicSettings.UsesPlex"/>: one that isn't set up yet makes whoever signs in this way its admin.
    /// </summary>
    public Task<SeerrSession> SignInPlexAsync(SeerrCaller caller, string authToken, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/plex", new { authToken }, cancellationToken);

    /// <summary>Asks Seerr to start Quick Connect at its Jellyfin server (Seerr 3.4 and later; older versions answer 404).</summary>
    public async Task<SeerrQuickConnect> InitiateQuickConnectAsync(SeerrCaller caller, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Post, "auth/jellyfin/quickconnect/initiate", new { }, cancellationToken);
        return await ReadAsync<SeerrQuickConnect>(response, "POST /api/v1/auth/jellyfin/quickconnect/initiate", cancellationToken);
    }

    public Task<SeerrSession> AuthenticateQuickConnectAsync(SeerrCaller caller, string secret, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/jellyfin/quickconnect/authenticate", new { secret }, cancellationToken);

    public async Task<SeerrStatus> GetStatusAsync(SeerrCaller caller, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Get, "status", null, cancellationToken);
        return await ReadAsync<SeerrStatus>(response, "GET /api/v1/status", cancellationToken);
    }

    /// <summary>Throws <see cref="IntegrationException"/> unless Seerr accepts <see cref="SeerrCaller.ApiKey"/>.</summary>
    public async Task CheckApiKeyAsync(SeerrCaller caller, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Get, "auth/me", null, cancellationToken);
    }

    private async Task<SeerrSession> SignInAsync(SeerrCaller caller, string path, object body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Post, path, body, cancellationToken);
        return SessionFrom(response) ?? throw new IntegrationException(App, $"POST /api/v1/{path}", null);
    }

    /// <summary>The <c>connect.sid</c> value from the answer's Set-Cookie headers, URL-decoded, or null.</summary>
    internal static SeerrSession? SessionFrom(HttpResponseMessage response) =>
        CookieValue(response, SessionCookie) is { } value ? new SeerrSession(Uri.UnescapeDataString(value)) : null;

    /// <summary>The raw value of the first non-empty Set-Cookie named <paramref name="name"/>, or null.</summary>
    private static string? CookieValue(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return null;
        }

        foreach (var cookie in cookies)
        {
            var pair = cookie.Split(';', 2)[0].Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim() == name && pair[1].Trim() is { Length: > 0 and <= 4096 } value)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// Sends one call. A refused POST (403) while no CSRF token is known yet may be Seerr's CSRF protection: then one GET
    /// fetches the token and, only if Seerr handed one out, the POST is sent once more with it.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(SeerrCaller caller, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var hadToken = caller.Csrf.HasToken;
        var response = await SendOnceAsync(caller, method, path, body, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden && method != HttpMethod.Get && !hadToken)
        {
            if (!caller.Csrf.HasToken)
            {
                using (await SendOnceAsync(caller, HttpMethod.Get, "status", null, cancellationToken))
                {
                }
            }

            if (caller.Csrf.HasToken)
            {
                response.Dispose();
                response = await SendOnceAsync(caller, method, path, body, cancellationToken);
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new IntegrationException(App, $"{method.Method} /api/v1/{path.Split('?')[0]}", status);
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(SeerrCaller caller, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var baseUrl = caller.BaseUrl.AbsoluteUri.EndsWith('/') ? caller.BaseUrl : new Uri(caller.BaseUrl.AbsoluteUri + "/");
        using var request = new HttpRequestMessage(method, new Uri(baseUrl, "api/v1/" + path));
        if (!string.IsNullOrEmpty(caller.ClientIp))
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", caller.ClientIp);
        }

        if (!string.IsNullOrEmpty(caller.ApiKey))
        {
            if (caller.ApiKey.Any(char.IsControl))
            {
                throw new IntegrationException("The Seerr API key contains control characters, so it can't be sent.");
            }

            request.Headers.TryAddWithoutValidation("X-Api-Key", caller.ApiKey);
            if (caller.ActAsUserId is { } actAs)
            {
                request.Headers.TryAddWithoutValidation("X-API-User", actAs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var csrf = caller.Csrf;
        if (method != HttpMethod.Get && csrf.HasToken && !csrf.Secret!.Any(c => char.IsControl(c) || c == ';') && !csrf.Token!.Any(char.IsControl))
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"{SeerrCsrf.SecretCookie}={csrf.Secret}");
            request.Headers.TryAddWithoutValidation(SeerrCsrf.TokenHeader, csrf.Token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        var response = await http.SendAsync(request, cancellationToken);

        // With CSRF protection on, every answer refreshes these; keep the latest for the next POST of this exchange.
        if (CookieValue(response, SeerrCsrf.SecretCookie) is { } secret)
        {
            csrf.Secret = secret;
        }

        if (CookieValue(response, SeerrCsrf.TokenCookie) is { } token)
        {
            csrf.Token = Uri.UnescapeDataString(token);
        }

        return response;
    }
    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, string step, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("Empty answer");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new IntegrationException(App, step, null);
        }
    }
}
