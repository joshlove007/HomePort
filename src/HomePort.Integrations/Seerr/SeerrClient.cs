using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Integrations.Seerr;

/// <summary>The Seerr (or Overseerr) server for one call, the browser's address, and the API key when the call needs one.</summary>
public sealed record SeerrCaller(Uri BaseUrl, string? ClientIp = null, string? ApiKey = null)
{
    public override string ToString() => $"SeerrCaller {{ BaseUrl = {BaseUrl} }}";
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

/// <summary>
/// The parts of Seerr's API (<c>/api/v1</c>, from Seerr's public OpenAPI description) HomePort uses to sign people in
/// and to test the connection. Sign-in answers carry the session in a <c>connect.sid</c> cookie, which is returned as a
/// <see cref="SeerrSession"/>. Non-success answers throw <see cref="IntegrationException"/>; transport problems
/// <see cref="HttpRequestException"/>.
/// </summary>
public sealed class SeerrClient(HttpClient http)
{
    public const string App = "Seerr";
    public const string SessionCookie = "connect.sid";

    /// <summary>Seerr's <c>mediaServerType</c> for Jellyfin and Emby.</summary>
    public const int JellyfinServer = 2;
    public const int EmbyServer = 3;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public const int MaxResponseBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Seerr's <c>mediaServerType</c> from its public settings (1 Plex, 2 Jellyfin, 3 Emby), or null when it doesn't say.</summary>
    public async Task<int?> GetMediaServerTypeAsync(SeerrCaller caller, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(caller, HttpMethod.Get, "settings/public", null, cancellationToken);
        var settings = await ReadAsync<JsonElement>(response, "GET /api/v1/settings/public", cancellationToken);
        return settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("mediaServerType", out var type) && type.TryGetInt32(out var value)
            ? value
            : null;
    }

    public Task<SeerrSession> SignInLocalAsync(SeerrCaller caller, string email, string password, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/local", new { email, password }, cancellationToken);

    public Task<SeerrSession> SignInJellyfinAsync(SeerrCaller caller, string username, string password, CancellationToken cancellationToken) =>
        SignInAsync(caller, "auth/jellyfin", new { username, password }, cancellationToken);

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
    internal static SeerrSession? SessionFrom(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return null;
        }

        foreach (var cookie in cookies)
        {
            var pair = cookie.Split(';', 2)[0].Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim() == SessionCookie && pair[1].Trim().Length > 0)
            {
                return new SeerrSession(Uri.UnescapeDataString(pair[1].Trim()));
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(SeerrCaller caller, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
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
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new IntegrationException(App, $"{method.Method} /api/v1/{path}", status);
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
