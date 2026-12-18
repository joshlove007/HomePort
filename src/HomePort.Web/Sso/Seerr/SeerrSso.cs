using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.Seerr;
using HomePort.Web.Auth;
using HomePort.Web.Sso.Jellyfin;

namespace HomePort.Web.Sso.Seerr;

/// <summary>
/// Signs people in to Seerr (or Overseerr) when they sign in to HomePort and re-issues Seerr's <c>connect.sid</c>
/// session cookie on the shared cookie domain, so Seerr on its own subdomain sees it (docs/spec/auth-and-sso.md §7.3).
/// Password sign-ins use Seerr's Jellyfin or local sign-in with the person's password, then the fallback account if one
/// is set. Single sign-on users of a Jellyfin-backed Seerr use Quick Connect, approved for their Jellyfin account
/// with Jellyfin's API key; there is no fallback for them.
/// </summary>
internal static class SeerrSso
{
    public const string SessionCookie = SeerrClient.SessionCookie;

    /// <summary>
    /// Signs <paramref name="signIn"/>'s person in to Seerr and sets the cookie. Returns how, or why nothing was done.
    /// Throws <see cref="IntegrationException"/> or <see cref="HttpRequestException"/> when Seerr refuses or can't be reached.
    /// </summary>
    public static async Task<string> SignInAsync(SignInEvent signIn, SeerrSsoSettings settings, JellyfinSsoSettings jellyfin, CancellationToken cancellationToken)
    {
        if (settings.ApiUrl is not { } url)
        {
            return "skipped: the Seerr URL isn't set";
        }

        var http = signIn.Http;
        var client = SsoHttp.SeerrFor(http.RequestServices, settings);
        var caller = new SeerrCaller(url, SsoCookies.ClientIp(http));
        SeerrSession session;
        string how;
        if (!string.IsNullOrEmpty(signIn.Password))
        {
            var authType = await AuthTypeAsync(client, caller, settings, cancellationToken);
            (var signedIn, how) = await PasswordSignInAsync(client, caller, settings, authType, signIn, http.RequestServices, cancellationToken);
            if (signedIn is null)
            {
                return how;
            }

            session = signedIn;
        }
        else if (JellyfinSso.IsSingleSignOn(signIn) && jellyfin.QuickConnectForOidc)
        {
            if (await AuthTypeAsync(client, caller, settings, cancellationToken) != SeerrSsoSettings.AuthJellyfin)
            {
                return "skipped: Seerr doesn't use Jellyfin, so single sign-on users can't be signed in without a password";
            }

            if (jellyfin.ApiUrl is not { } jellyfinUrl || await JellyfinSso.ApiKeyAsync(http.RequestServices, jellyfin, cancellationToken) is not { } apiKey)
            {
                return "skipped: Quick Connect needs the Jellyfin URL and API key";
            }

            var jellyfinClient = SsoHttp.JellyfinFor(http.RequestServices, jellyfin);
            var admin = new JellyfinCaller(jellyfinUrl, JellyfinSso.ServerDeviceId, apiKey);
            if (await JellyfinAccounts.FindUserAsync(jellyfinClient, admin, signIn, cancellationToken) is not { } user)
            {
                return "skipped: no enabled Jellyfin account has one of their trusted names";
            }

            var started = await client.InitiateQuickConnectAsync(caller, cancellationToken);
            if (string.IsNullOrEmpty(started.Code) || string.IsNullOrEmpty(started.Secret))
            {
                throw new IntegrationException(SeerrClient.App, "POST /api/v1/auth/jellyfin/quickconnect/initiate", null);
            }

            await jellyfinClient.AuthorizeQuickConnectAsync(admin, started.Code, user.Id!, cancellationToken);
            session = await client.AuthenticateQuickConnectAsync(caller, started.Secret, cancellationToken);
            how = "with Quick Connect";
        }
        else
        {
            return "skipped: no password and no Quick Connect for this sign-in";
        }

        // HttpOnly, unlike Organizr: only Seerr's server reads it (docs/spec/auth-and-sso.md §9 item 12).
        await SsoCookies.SetAsync(http, SessionCookie, session.ConnectSid, scriptReadable: false, cancellationToken);
        return how;
    }

    /// <summary><c>local</c> or <c>jellyfin</c>; <c>auto</c> asks Seerr which media server it uses (Jellyfin and Emby mean <c>jellyfin</c>).</summary>
    internal static async Task<string> AuthTypeAsync(SeerrClient client, SeerrCaller caller, SeerrSsoSettings settings, CancellationToken cancellationToken)
    {
        var configured = settings.AuthType?.Trim().ToLowerInvariant();
        if (configured is SeerrSsoSettings.AuthLocal or SeerrSsoSettings.AuthJellyfin)
        {
            return configured;
        }

        return await client.GetMediaServerTypeAsync(caller, cancellationToken) is SeerrClient.JellyfinServer or SeerrClient.EmbyServer
            ? SeerrSsoSettings.AuthJellyfin
            : SeerrSsoSettings.AuthLocal;
    }

    /// <summary>
    /// The person's own Seerr sign-in, else the fallback account when one is set. A null session means nothing could be
    /// tried; the text says why.
    /// </summary>
    private static async Task<(SeerrSession? Session, string How)> PasswordSignInAsync(
        SeerrClient client, SeerrCaller caller, SeerrSsoSettings settings, string authType, SignInEvent signIn, IServiceProvider services, CancellationToken cancellationToken)
    {
        IntegrationException? refused = null;
        try
        {
            if (authType == SeerrSsoSettings.AuthJellyfin)
            {
                return (await client.SignInJellyfinAsync(caller, signIn.User.Username, signIn.Password!, cancellationToken), "with their Jellyfin password");
            }

            if (!string.IsNullOrWhiteSpace(signIn.User.Email))
            {
                return (await client.SignInLocalAsync(caller, signIn.User.Email, signIn.Password!, cancellationToken), "with their password");
            }
        }
        catch (IntegrationException exception) when (HasFallback(settings))
        {
            refused = exception;
        }

        if (!HasFallback(settings))
        {
            return (null, "skipped: they have no email address for Seerr's local sign-in and there's no fallback account");
        }

        if (await FallbackPasswordAsync(services, settings, cancellationToken) is not { } fallbackPassword)
        {
            return refused is null ? (null, "skipped: the fallback account's password isn't set") : throw refused;
        }

        return (await client.SignInLocalAsync(caller, settings.FallbackUser.Trim(), fallbackPassword, cancellationToken), "as the fallback account");
    }

    private static bool HasFallback(SeerrSsoSettings settings) => !string.IsNullOrWhiteSpace(settings.FallbackUser);

    private static async Task<string?> FallbackPasswordAsync(IServiceProvider services, SeerrSsoSettings settings, CancellationToken cancellationToken) =>
        await services.GetRequiredService<SecretStore>().ResolveAsync(
            SeerrSsoSettings.FallbackPasswordSecret,
            string.IsNullOrWhiteSpace(settings.FallbackPasswordFile) ? null : settings.FallbackPasswordFile.Trim(),
            cancellationToken) is { Length: > 0 } password
            ? password
            : null;
}
