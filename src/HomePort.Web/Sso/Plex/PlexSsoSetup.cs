using HomePort.Integrations.PlexTv;
using HomePort.Web.Auth;

namespace HomePort.Web.Sso.Plex;

/// <summary>Plex single sign-on: the plex.tv client, the sign-in and sign-out hooks, and the account linking routes.</summary>
internal static class PlexSsoSetup
{
    public static void AddHomePortPlexSso(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpClient<PlexTvClient>(PlexTvClient.Configure)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        var hooks = builder.SignInHooks();
        hooks.OnSignedIn(PlexSso.OnSignedInAsync);
        hooks.OnSigningOut(PlexSso.ClearCookieAsync);
    }

    /// <summary>
    /// Right after <c>UseAuthentication</c>, before <c>UseAuthorization</c> (whose refusals end the request): deletes an
    /// <c>mpt</c> cookie that outlived its session.
    /// </summary>
    public static void UsePlexSso(this WebApplication app) => app.Use(PlexSso.ClearStaleCookieAsync);
}
