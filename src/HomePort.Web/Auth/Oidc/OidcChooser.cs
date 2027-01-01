using System.Security.Cryptography;
using HomePort.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Whether "Sign in with SHIP" asks SHIP to show who's signing in: after the last session in this browser was signed out,
/// ended from elsewhere (an Admin, "sign out everywhere", SHIP) or locked, whether or not SHIP could be reached then.
/// Not after a session that only timed out.
/// </summary>
internal static class OidcChooser
{
    /// <summary>
    /// Holds which session from SHIP was last here (encrypted), so how it ended can be looked up later, or
    /// <see cref="Ask"/>. Only sent to the sign-in addresses.
    /// </summary>
    public const string Cookie = "homeport_sso_choose";

    /// <summary>
    /// The same for a session that began without SHIP. A cookie of its own: the sign-in page can't see
    /// <see cref="Cookie"/>, and signing in another way mustn't replace what it says, since only SHIP can show who is there.
    /// </summary>
    public const string OtherCookie = "homeport_sso_choose_other";

    private const string Ask = "1";

    // Found to be ended while this same request is served: it came without the cookie that says so.
    private static readonly object EndedNow = new();

    // The longest a browser keeps a cookie, and longer than any session (a year at most).
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);

    /// <summary>A session started here. <see cref="Sessions.StartAsync"/> calls this, so no way of signing in can leave it out.</summary>
    public static async Task StartedAsync(HttpContext http, Session session)
    {
        var ship = OidcPresets.Find(OidcSessionInfo.ProviderOf(session.Method) ?? string.Empty) is { } preset &&
                   await ShipSignIn.IsShipAsync(http.RequestServices, preset, http.RequestAborted);
        Set(http, ship ? Cookie : OtherCookie, Protector(http).Protect(session.Id));
        if (ship)
        {
            // All the others go, or SHIP would be asked every time. After a second step this runs on the sign-in page,
            // which isn't sent any of them.
            FlowCookies.DeleteFromTrial(http, Cookie, Options(http, null));
            FlowCookies.Delete(http, OtherCookie, Options(http, null), unseen: true);
        }
    }

    /// <summary>Somebody signed out here, or their session turned out to be ended.</summary>
    public static void Ended(HttpContext http)
    {
        http.Items[EndedNow] = true;
        Set(http, Cookie, Ask);
    }

    /// <summary>
    /// For a session this browser still has and that isn't usable: <see cref="Ended"/> unless it only timed out. An app's
    /// own address never gets the cookie.
    /// </summary>
    public static async Task RefusedAsync(HttpContext http, string? sessionId)
    {
        if (sessionId is not null && !http.Response.HasStarted &&
            Uri.TryCreate(OidcFlow.BaseUrl(http), UriKind.Absolute, out var home) && string.Equals(home.IdnHost, http.Request.Host.Host, StringComparison.OrdinalIgnoreCase) &&
            await WasEndedAsync(http, sessionId))
        {
            Ended(http);
        }
    }

    /// <summary>What a plain sign-in at this provider asks for besides, or null: only SHIP.</summary>
    public static async Task<OidcStartOptions?> OptionsAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider)
    {
        if (!await ShouldAskAsync(http) || !await ShipSignIn.IsShipAsync(http.RequestServices, preset, http.RequestAborted))
        {
            return null;
        }

        var discovery = await http.RequestServices.GetRequiredService<OidcHttp>().GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, http.RequestAborted);
        return discovery.SupportsPrompt("select_account") ? new OidcStartOptions(Prompt: "select_account", ChooseAccount: true, StayOnError: true) : Instead(discovery);
    }

    /// <summary>For a SHIP that has no such page yet: it asks for the password, which shows who's signing in too.</summary>
    /// <remarks>Without <c>ChooseAccount</c>, so a SHIP that refuses this too isn't asked again.</remarks>
    public static OidcStartOptions Instead(OidcDiscovery discovery) => new(Prompt: discovery.SupportsPrompt("login") ? "login" : null, StayOnError: true);

    private static async Task<bool> ShouldAskAsync(HttpContext http)
    {
        if (ScreenLock.LockedSessionId(http) is not null || http.Items.ContainsKey(EndedNow))
        {
            return true;
        }

        // Any one of them is enough: asking once too often does no harm.
        foreach (var value in FlowCookies.ReadAll(http, Cookie).Concat(FlowCookies.ReadAll(http, OtherCookie)))
        {
            if (await SaysEndedAsync(http, value))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> SaysEndedAsync(HttpContext http, string value)
    {
        if (value == Ask)
        {
            return true;
        }

        try
        {
            return await WasEndedAsync(http, Protector(http).Unprotect(value));
        }
        catch (CryptographicException)
        {
            return true;
        }
    }

    // A timed-out session isn't marked in any way: its row just has a time that has passed.
    private static async Task<bool> WasEndedAsync(HttpContext http, string sessionId) =>
        !await http.RequestServices.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && !s.Revoked && !s.ScreenLocked && !s.User!.Locked && !s.User.Disabled, http.RequestAborted);

    private static void Set(HttpContext http, string cookie, string value) => FlowCookies.Append(http, cookie, value, Options(http, Lifetime));

    private static CookieOptions Options(HttpContext http, TimeSpan? maxAge) => new()
    {
        Path = http.Request.PathBase + OidcPending.CookiePath, HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true, MaxAge = maxAge,
    };

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Oidc.LastSession");
}
