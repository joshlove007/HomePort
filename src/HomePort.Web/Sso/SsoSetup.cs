using HomePort.Web.Auth;

namespace HomePort.Web.Sso;

/// <summary>
/// Single sign-on into Jellyfin and Seerr (docs/spec/auth-and-sso.md §7.2 and §7.3): sign-in hooks that set the apps'
/// cookies, their HTTP clients, and the Jellyfin plugin routes (<c>Compat/JellyfinPluginCompatEndpoints.cs</c>). The
/// admin pages are <c>Components/Admin/Sso/</c>.
/// </summary>
internal static class SsoSetup
{
    public static void AddHomePortSso(this WebApplicationBuilder builder)
    {
        builder.Services.AddSsoHttpClients();
        var hooks = builder.SignInHooks();
        hooks.OnSignedIn(SsoSignIn.SignedInAsync);
        hooks.OnSigningOut(SsoSignIn.SigningOutAsync);
    }

    /// <summary>After authentication: clears SSO cookies a browser keeps after its HomePort session ended.</summary>
    public static void UseHomePortSso(this WebApplication app) => app.Use(SsoSignIn.ClearStaleCookiesAsync);
}
