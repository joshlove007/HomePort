using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Web.Auth;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Signs people in to Jellyfin when they sign in to HomePort and hands the session to Jellyfin's web client through the
/// <c>jellyfin_credentials</c> cookie, which Josh's HomePort SSO plugin (formerly Organizr SSO) reads on Jellyfin's
/// own subdomain
/// (docs/spec/compatibility.md §B). When Jellyfin is behind the built-in gate only its own host gets that cookie
/// (<see cref="JellyfinHandoff"/>); otherwise it is written on the parent domain. Password sign-ins use the person's password; single sign-on uses Quick Connect,
/// approved with the API key (<see cref="JellyfinAccounts"/>). Each sign-in produces a new Jellyfin access token,
/// which is how the plugin notices a new session.
/// </summary>
internal static class JellyfinSso
{
    public const string CredentialsCookie = "jellyfin_credentials";

    /// <summary>The device HomePort's own API-key calls (user lookup, approval, plugin install) come from.</summary>
    public const string ServerDeviceId = "HomePort";

    private static readonly JsonSerializerOptions CookieJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Signs <paramref name="signIn"/>'s person in to Jellyfin and sets the cookie. Returns how, or why nothing was done.
    /// Throws <see cref="IntegrationException"/> or <see cref="HttpRequestException"/> when Jellyfin refuses or can't be reached.
    /// </summary>
    public static async Task<string> SignInAsync(SignInEvent signIn, JellyfinSsoSettings settings, CancellationToken cancellationToken)
    {
        if (settings.ApiUrl is not { } url)
        {
            return "skipped: the Jellyfin URL isn't set";
        }

        var http = signIn.Http;
        var client = SsoHttp.JellyfinFor(http.RequestServices, settings);
        var caller = new JellyfinCaller(url, DeviceId(signIn.User.Id, http.Request.Headers.UserAgent.ToString()), null, SsoCookies.ClientIp(http));
        JellyfinAuthResult result;
        string how;
        if (!string.IsNullOrEmpty(signIn.Password))
        {
            result = await client.AuthenticateByNameAsync(caller, signIn.User.Username, signIn.Password, cancellationToken);
            how = "with their password";
        }
        else if (IsSingleSignOn(signIn) && settings.QuickConnectForOidc)
        {
            if (await ApiKeyAsync(http.RequestServices, settings, cancellationToken) is not { } apiKey)
            {
                return "skipped: Quick Connect needs the Jellyfin API key";
            }

            var admin = new JellyfinCaller(url, ServerDeviceId, apiKey);
            if (await JellyfinAccounts.FindUserAsync(client, admin, signIn, cancellationToken) is not { } user)
            {
                return "skipped: no enabled Jellyfin account has one of their trusted names";
            }

            var started = await client.InitiateQuickConnectAsync(caller, cancellationToken);
            if (string.IsNullOrEmpty(started.Code) || string.IsNullOrEmpty(started.Secret))
            {
                throw new IntegrationException(JellyfinClient.App, "POST /QuickConnect/Initiate", null);
            }

            await client.AuthorizeQuickConnectAsync(admin, started.Code, user.Id!, cancellationToken);
            result = await client.AuthenticateWithQuickConnectAsync(caller, started.Secret, cancellationToken);
            how = "with Quick Connect";
        }
        else
        {
            return "skipped: no password and no Quick Connect for this sign-in";
        }

        if (string.IsNullOrEmpty(result.AccessToken) || string.IsNullOrEmpty(result.ServerId) || string.IsNullOrEmpty(result.User?.Id))
        {
            throw new IntegrationException(JellyfinClient.App, "the sign-in", null);
        }

        var credentials = CredentialsJson(settings.BrowserUrl!, result);
        // Checked against the gate as it is now, after the awaits above: settings may have changed meanwhile.
        switch (JellyfinHandoff.Target(http, settings))
        {
            case (HandoffTarget.Handoff, { } host):
                // Jellyfin is behind the built-in gate: only its own host gets the readable cookie (JellyfinHandoff).
                await JellyfinHandoff.SetAsync(http, host, credentials, cancellationToken);
                return how + ", handed to " + host + " through the gate";
            case (HandoffTarget.Skip, var gated):
                // Never fall back to the shared readable cookie for a gated host.
                return $"skipped: {gated} is behind the gate, but the gate's Jellyfin settings changed during the sign-in";
        }

        // Script-readable: the plugin reads it with document.cookie on Jellyfin's subdomain. So can every sibling app's
        // scripts, which is why an admin may cut its lifetime short (CookieMinutes).
        await SsoCookies.SetAsync(http, CredentialsCookie, credentials, scriptReadable: true,
            settings.CookieMinutes > 0 ? TimeSpan.FromMinutes(Math.Min(settings.CookieMinutes, JellyfinSsoSettings.MaxCookieMinutes)) : null, cancellationToken);
        return how;
    }

    /// <summary>
    /// The cookie's JSON, exactly the shape the plugin reads: <c>{"Servers":[{"ManualAddress","Id","UserId","AccessToken"}]}</c>.
    /// </summary>
    internal static string CredentialsJson(string serverUrl, JellyfinAuthResult result) =>
        JsonSerializer.Serialize(new Credentials([new Server(serverUrl, result.ServerId!, result.User!.Id!, result.AccessToken!)]), CookieJson);

    public static async Task<string?> ApiKeyAsync(IServiceProvider services, JellyfinSsoSettings settings, CancellationToken cancellationToken) =>
        await services.GetRequiredService<SecretStore>().ResolveAsync(
            JellyfinSsoSettings.ApiKeySecret, string.IsNullOrWhiteSpace(settings.ApiKeyFile) ? null : settings.ApiKeyFile.Trim(), cancellationToken) is { Length: > 0 } key
            ? key
            : null;

    public static bool IsSingleSignOn(SignInEvent signIn) => signIn.Method.StartsWith("oidc:", StringComparison.Ordinal);

    /// <summary>One stable device per HomePort user and browser, so signing in again replaces that device's Jellyfin session.</summary>
    internal static string DeviceId(int userId, string userAgent) =>
        "HomePort_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{userAgent}")))[..16];

    private sealed record Credentials(IReadOnlyList<Server> Servers);

    private sealed record Server(
        [property: JsonPropertyName("ManualAddress")] string ManualAddress,
        [property: JsonPropertyName("Id")] string Id,
        [property: JsonPropertyName("UserId")] string UserId,
        [property: JsonPropertyName("AccessToken")] string AccessToken);
}
