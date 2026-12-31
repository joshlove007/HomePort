using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Whether "Sign in with SHIP" asks SHIP to show who's signing in. A browser that has had a single sign-on session keeps
/// a cookie, so the next sign-in there never goes through on its own, however that session ended: signed out here, ended
/// from another device, timed out, or signed out while SHIP couldn't be reached.
/// </summary>
internal static class OidcChooser
{
    /// <summary>Only sent to the sign-in addresses. It says nothing about who.</summary>
    public const string Cookie = "homeport_sso_choose";

    // The longest a browser keeps a cookie.
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);

    public static void Remember(HttpContext http) => FlowCookies.Append(http, Cookie, "1", new CookieOptions
    {
        Path = OidcPending.CookiePath, HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true, MaxAge = Lifetime,
    });

    /// <summary>As <see cref="Remember"/>, when session <paramref name="sessionId"/> began with single sign-on. An app's own address never gets the cookie.</summary>
    public static async Task RememberIfOidcAsync(HttpContext http, string? sessionId)
    {
        if (sessionId is null || http.Response.HasStarted ||
            !Uri.TryCreate(OidcFlow.BaseUrl(http), UriKind.Absolute, out var home) || !string.Equals(home.IdnHost, http.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var method = await http.RequestServices.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId).Select(s => s.Method).FirstOrDefaultAsync(http.RequestAborted);
        if (OidcSessionInfo.ProviderOf(method) is not null)
        {
            Remember(http);
        }
    }

    /// <summary>What a plain sign-in at this provider asks for besides, or null: only SHIP, in a browser with the cookie.</summary>
    public static async Task<OidcStartOptions?> OptionsAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider)
    {
        if (FlowCookies.Read(http, Cookie) is null || !await ShipSignIn.IsShipAsync(http.RequestServices, preset, http.RequestAborted))
        {
            return null;
        }

        var discovery = await http.RequestServices.GetRequiredService<OidcHttp>().GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, http.RequestAborted);
        return discovery.SupportsPrompt("select_account") ? new OidcStartOptions(Prompt: "select_account", ChooseAccount: true) : Instead(discovery);
    }

    /// <summary>For a SHIP that has no such page yet: it asks for the password, which shows who's signing in too.</summary>
    public static OidcStartOptions? Instead(OidcDiscovery discovery) => discovery.SupportsPrompt("login") ? new OidcStartOptions(Prompt: "login") : null;
}
