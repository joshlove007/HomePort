using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace HomePort.Integrations.Jellyfin;

/// <summary>
/// The parts of Jellyfin's REST API HomePort uses (from Jellyfin's public OpenAPI description): signing people in by
/// password or Quick Connect, finding users, and installing a plugin. Every call carries Jellyfin's
/// <c>Authorization: MediaBrowser ...</c> header (10.11 refuses the legacy <c>X-Emby-Authorization</c> by default).
/// Non-success answers throw <see cref="IntegrationException"/>; transport problems <see cref="HttpRequestException"/>.
/// </summary>
public sealed class JellyfinClient(HttpClient http)
{
    public const string App = "Jellyfin";
    public const string ClientName = "HomePort";
    public const string ClientVersion = "1.0";

    /// <summary>For one call; sign-in also bounds the whole exchange with its own budget.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Jellyfin's answers here are small; anything larger is refused rather than buffered.</summary>
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    // Jellyfin's JSON is PascalCase and its input binding ignores case.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = null };

    public Task<JellyfinAuthResult> AuthenticateByNameAsync(JellyfinCaller caller, string username, string password, CancellationToken cancellationToken) =>
        SendAsync<JellyfinAuthResult>(caller, HttpMethod.Post, "Users/AuthenticateByName", null, new { Username = username, Pw = password }, cancellationToken);

    /// <summary>Starts Quick Connect for <paramref name="caller"/>'s device. Jellyfin 10.8 and older only take GET.</summary>
    public async Task<JellyfinQuickConnect> InitiateQuickConnectAsync(JellyfinCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync<JellyfinQuickConnect>(caller, HttpMethod.Post, "QuickConnect/Initiate", null, null, cancellationToken);
        }
        catch (IntegrationException exception) when (exception.Status == (int)HttpStatusCode.MethodNotAllowed)
        {
            return await SendAsync<JellyfinQuickConnect>(caller, HttpMethod.Get, "QuickConnect/Initiate", null, null, cancellationToken);
        }
    }

    /// <summary>Approves a Quick Connect code for <paramref name="userId"/>. <paramref name="admin"/> carries the API key.</summary>
    public async Task AuthorizeQuickConnectAsync(JellyfinCaller admin, string code, string userId, CancellationToken cancellationToken)
    {
        var query = $"code={Uri.EscapeDataString(code)}&userId={Uri.EscapeDataString(userId)}";
        if (!await SendAsync<bool>(admin, HttpMethod.Post, "QuickConnect/Authorize", query, null, cancellationToken))
        {
            throw new IntegrationException(App, "POST /QuickConnect/Authorize", null);
        }
    }

    public Task<JellyfinAuthResult> AuthenticateWithQuickConnectAsync(JellyfinCaller caller, string secret, CancellationToken cancellationToken) =>
        SendAsync<JellyfinAuthResult>(caller, HttpMethod.Post, "Users/AuthenticateWithQuickConnect", null, new { Secret = secret }, cancellationToken);

    public async Task<IReadOnlyList<JellyfinUser>> GetUsersAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        await SendAsync<List<JellyfinUser>>(admin, HttpMethod.Get, "Users", null, null, cancellationToken);

    public Task<JellyfinPublicInfo> GetPublicInfoAsync(JellyfinCaller caller, CancellationToken cancellationToken) =>
        SendAsync<JellyfinPublicInfo>(caller, HttpMethod.Get, "System/Info/Public", null, null, cancellationToken);

    public Task<JellyfinSystemInfo> GetSystemInfoAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        SendAsync<JellyfinSystemInfo>(admin, HttpMethod.Get, "System/Info", null, null, cancellationToken);

    public Task<bool> IsQuickConnectEnabledAsync(JellyfinCaller caller, CancellationToken cancellationToken) =>
        SendAsync<bool>(caller, HttpMethod.Get, "QuickConnect/Enabled", null, null, cancellationToken);

    public async Task<IReadOnlyList<JellyfinPluginInfo>> GetPluginsAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        await SendAsync<List<JellyfinPluginInfo>>(admin, HttpMethod.Get, "Plugins", null, null, cancellationToken);

    public async Task<IReadOnlyList<JellyfinRepository>> GetRepositoriesAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        await SendAsync<List<JellyfinRepository>>(admin, HttpMethod.Get, "Repositories", null, null, cancellationToken);

    /// <summary>Replaces Jellyfin's whole repository list.</summary>
    public Task SetRepositoriesAsync(JellyfinCaller admin, IReadOnlyList<JellyfinRepository> repositories, CancellationToken cancellationToken) =>
        SendAsync(admin, HttpMethod.Post, "Repositories", null, repositories, cancellationToken);

    public Task InstallPackageAsync(JellyfinCaller admin, string name, Guid assemblyGuid, string repositoryUrl, CancellationToken cancellationToken) =>
        SendAsync(
            admin,
            HttpMethod.Post,
            "Packages/Installed/" + Uri.EscapeDataString(name),
            $"assemblyGuid={assemblyGuid.ToString("D", CultureInfo.InvariantCulture)}&repositoryUrl={Uri.EscapeDataString(repositoryUrl)}",
            null,
            cancellationToken);

    public async Task<IReadOnlyList<JellyfinSession>> GetSessionsAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        await SendAsync<List<JellyfinSession>>(admin, HttpMethod.Get, "Sessions", null, null, cancellationToken);

    public Task RestartAsync(JellyfinCaller admin, CancellationToken cancellationToken) =>
        SendAsync(admin, HttpMethod.Post, "System/Restart", null, null, cancellationToken);

    /// <summary>The <c>Authorization</c> header value. Quotes and control characters can't appear in any part.</summary>
    public static string AuthorizationHeader(string deviceId, string? token)
    {
        var header = $"MediaBrowser Client=\"{ClientName}\", Device=\"{ClientName}\", DeviceId=\"{Check(deviceId)}\", Version=\"{ClientVersion}\"";
        return string.IsNullOrEmpty(token) ? header : $"{header}, Token=\"{Check(token)}\"";
    }

    private static string Check(string value) =>
        value.Any(c => c == '"' || c == '\\' || char.IsControl(c))
            ? throw new IntegrationException("A Jellyfin device id or key contains quotes or control characters, so it can't be sent.")
            : value;

    private async Task<T> SendAsync<T>(JellyfinCaller caller, HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(caller, method, path, query, body, cancellationToken);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("Empty answer");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new IntegrationException(App, Step(method, path), null);
        }
    }

    private async Task SendAsync(JellyfinCaller caller, HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(caller, method, path, query, body, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendRawAsync(JellyfinCaller caller, HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken)
    {
        var url = new Uri(BaseWithSlash(caller.BaseUrl), query is null ? path : $"{path}?{query}");
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", AuthorizationHeader(caller.DeviceId, caller.Token));
        if (!string.IsNullOrEmpty(caller.ClientIp))
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", caller.ClientIp);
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
            throw new IntegrationException(App, Step(method, path), status);
        }

        return response;
    }

    private static string Step(HttpMethod method, string path) => $"{method.Method} /{path}";

    /// <summary>The base URL with a trailing slash, so relative paths keep a path prefix like <c>/jellyfin</c>.</summary>
    internal static Uri BaseWithSlash(Uri baseUrl) =>
        baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
}
