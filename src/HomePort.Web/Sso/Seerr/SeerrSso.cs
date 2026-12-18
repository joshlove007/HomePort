using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.PlexTv;
using HomePort.Integrations.Seerr;
using HomePort.Web.Auth;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Plex;

namespace HomePort.Web.Sso.Seerr;

/// <summary>
/// Signs people in to Seerr (or Overseerr) when they sign in to HomePort and re-issues Seerr's <c>connect.sid</c>
/// session cookie on the shared cookie domain, so Seerr on its own subdomain sees it (docs/spec/auth-and-sso.md §7.3).
/// Someone who linked their Plex account is signed in to a Seerr set up with Plex with their Plex token, whichever way
/// they signed in to HomePort. Password sign-ins otherwise use Seerr's Jellyfin or local sign-in with the person's
/// password. Either way the fallback account is next, if one is set. Single sign-on users of a Jellyfin-backed Seerr
/// use Quick Connect, approved for their Jellyfin account with Jellyfin's API key; there is no fallback for them.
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
        var server = new SeerrServer(client, new SeerrCaller(url, SsoCookies.ClientIp(http)), settings);
        SeerrSession session;
        string how;
        if (await PlexTokenAsync(http.RequestServices, signIn.User.Id, cancellationToken) is { } plexToken &&
            await server.AuthTypeAsync(cancellationToken) == SeerrSsoSettings.AuthLocal &&
            (await server.PublicSettingsAsync(cancellationToken)).UsesPlex)
        {
            (session, how) = await PlexSignInAsync(server, plexToken, http.RequestServices, cancellationToken);
        }
        else if (!string.IsNullOrEmpty(signIn.Password))
        {
            var authType = await server.AuthTypeAsync(cancellationToken);
            (var signedIn, how) = await PasswordSignInAsync(server, authType, signIn, http.RequestServices, cancellationToken);
            if (signedIn is null)
            {
                return how;
            }

            session = signedIn;
        }
        else if (JellyfinSso.IsSingleSignOn(signIn) && jellyfin.QuickConnectForOidc)
        {
            if (await server.AuthTypeAsync(cancellationToken) != SeerrSsoSettings.AuthJellyfin)
            {
                return "skipped: Seerr doesn't use Jellyfin, so single sign-on users can't be signed in without a password or a linked Plex account";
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

            var started = await client.InitiateQuickConnectAsync(server.Caller, cancellationToken);
            if (string.IsNullOrEmpty(started.Code) || string.IsNullOrEmpty(started.Secret))
            {
                throw new IntegrationException(SeerrClient.App, "POST /api/v1/auth/jellyfin/quickconnect/initiate", null);
            }

            await jellyfinClient.AuthorizeQuickConnectAsync(admin, started.Code, user.Id!, cancellationToken);
            session = await client.AuthenticateQuickConnectAsync(server.Caller, started.Secret, cancellationToken);
            how = "with Quick Connect";
        }
        else
        {
            return "skipped: no password, linked Plex account or Quick Connect for this sign-in";
        }

        // HttpOnly, unlike Organizr: only Seerr's server reads it (docs/spec/auth-and-sso.md §9 item 12).
        await SsoCookies.SetAsync(http, SessionCookie, session.ConnectSid, scriptReadable: false, cancellationToken);
        return how;
    }

    /// <summary>The person's linked Plex token (<c>users.&lt;id&gt;.plexToken</c>), or null when there is none HomePort could use.</summary>
    private static async Task<string?> PlexTokenAsync(IServiceProvider services, int userId, CancellationToken cancellationToken)
    {
        var token = await services.GetRequiredService<SecretStore>().GetAsync(PlexSsoSettings.TokenSecretName(userId), cancellationToken);
        return PlexTvClient.IsTokenShaped(token) ? token : null;
    }

    /// <summary>Seerr's Plex sign-in with the person's token, else the fallback account when one is set.</summary>
    private static async Task<(SeerrSession Session, string How)> PlexSignInAsync(
        SeerrServer server, string plexToken, IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            return (await server.Client.SignInPlexAsync(server.Caller, plexToken, cancellationToken), "with their linked Plex account");
        }
        catch (IntegrationException) when (HasFallback(server.Settings))
        {
            if (await FallbackPasswordAsync(services, server.Settings, cancellationToken) is not { } fallbackPassword)
            {
                throw;
            }

            return (await server.Client.SignInLocalAsync(server.Caller, server.Settings.FallbackUser.Trim(), fallbackPassword, cancellationToken), "as the fallback account");
        }
    }

    /// <summary>
    /// The person's own Seerr sign-in, else the fallback account when one is set. A null session means nothing could be
    /// tried; the text says why.
    /// </summary>
    private static async Task<(SeerrSession? Session, string How)> PasswordSignInAsync(
        SeerrServer server, string authType, SignInEvent signIn, IServiceProvider services, CancellationToken cancellationToken)
    {
        var (client, caller, settings) = (server.Client, server.Caller, server.Settings);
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
