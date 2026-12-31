using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace HomePort.Web.Auth;

/// <summary>
/// The HomePort session cookie is always host-only, whatever <see cref="HomePortOptions.CookieDomain"/> says (that
/// covers only the Organizr-compatible and single sign-on cookies). Over https it's <c>__Host-homeport_session</c>
/// (Secure, Path=/, no Domain), so a sibling subdomain can neither receive it nor plant one; over plain http it's
/// <c>homeport_session</c>. Older versions put <c>homeport_session</c> on the shared cookie domain: a request that
/// carries only that old cookie is signed in once, the same ticket is reissued under the current name, and the old
/// cookie is expired on the shared domain and on this host.
/// </summary>
internal static class SessionCookie
{
    /// <summary>The name older versions used, and the name over plain http.</summary>
    public const string LegacyName = AuthSetup.CookieName;

    public const string SecurePrefix = "__Host-";

    /// <summary>The name over https.</summary>
    public const string SecureName = SecurePrefix + AuthSetup.CookieName;

    // In tickets issued since the cookie became host-only. An old cookie never has it, so a ticket that does and still
    // arrives under the old name over https was planted (cookie tossing from a sibling subdomain, or over plain http).
    internal const string HostOnlyMarker = ".homeport.hostonly";

    private const string FromLegacyItem = "homeport:session-from-legacy";

    /// <summary>The session cookie's name for this request.</summary>
    public static string Name(HttpContext http) => UsesSecureName(http) ? SecureName : LegacyName;

    /// <summary>
    /// Https requests, and requests for the https <see cref="HomePortOptions.PublicUrl"/>'s own host (a proxy that
    /// doesn't pass the scheme on). Another name over plain http (a LAN address) keeps signing in working there, since
    /// a browser drops a Secure cookie sent over http.
    /// </summary>
    internal static bool UsesSecureName(HttpContext http)
    {
        if (http.Request.IsHttps)
        {
            return true;
        }

        var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl;
        return Uri.TryCreate(publicUrl?.Trim(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
               string.Equals(url.IdnHost, http.Request.Host.Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether this request's session came from the old cookie (<see cref="SessionCookieManager"/> fell back to it).</summary>
    internal static bool CameFromLegacy(HttpContext http) => http.Items.ContainsKey(FromLegacyItem);

    internal static void NoteLegacy(HttpContext http) => http.Items[FromLegacyItem] = true;

    /// <summary>False for a ticket issued since the change that arrives under the old name over https (planted, see above).</summary>
    internal static bool Accepts(HttpContext http, AuthenticationProperties properties) =>
        !CameFromLegacy(http) || !properties.Items.ContainsKey(HostOnlyMarker);

    /// <summary>Cookie event: marks every ticket issued from now on.</summary>
    public static Task MarkAsync(CookieSigningInContext context)
    {
        context.Properties.Items[HostOnlyMarker] = "1";
        return Task.CompletedTask;
    }

    /// <summary>
    /// A request an open page makes by itself, with nobody there: the portal's minute-by-minute question about its up/down
    /// dots. It never renews a session, nor counts as "Last active".
    /// </summary>
    internal static bool IsUnattended(HttpRequest request) => request.Path.Equals(Tabs.TabsEndpoints.HealthPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Cookie event: an old ticket is never renewed as it is (it runs before <see cref="ValidateAsync"/>, which renews an
    /// accepted one with the marker). Otherwise a session kept behind the lock screen, which is refused without being
    /// signed out, would get a fresh unmarked ticket every few days and outlive the migration. An
    /// unattended request (<see cref="IsUnattended"/>) never renews one either.
    /// </summary>
    public static Task CheckSlidingAsync(CookieSlidingExpirationContext context)
    {
        if (!context.Properties.Items.ContainsKey(HostOnlyMarker) || IsUnattended(context.Request))
        {
            context.ShouldRenew = false;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Cookie event around <paramref name="validate"/> (<see cref="Sessions.ValidateAsync"/>): refuses a planted ticket,
    /// then reissues an old one under the current name (the cookie manager expires the old cookie as it writes the new
    /// one), and renews a current cookie that still has an old copy beside it so that copy goes too.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context, Func<CookieValidatePrincipalContext, Task> validate)
    {
        var http = context.HttpContext;
        if (!Accepts(http, context.Properties))
        {
            context.RejectPrincipal();
            // Expires the planted cookie: the cookie manager deletes the old name wherever it can be.
            await http.SignOutAsync(AuthSetup.Scheme);
            return;
        }

        await validate(context);
        // Over http the names match, so only the missing marker tells an old ticket (maybe on the shared domain) apart.
        if (context.Principal is not null &&
            (CameFromLegacy(http) || !context.Properties.Items.ContainsKey(HostOnlyMarker) || HasLegacyBeside(http)))
        {
            context.Properties.Items[HostOnlyMarker] = "1";
            context.ShouldRenew = true;
        }
    }

    private static bool HasLegacyBeside(HttpContext http) =>
        Name(http) != LegacyName && http.Request.Cookies.ContainsKey(LegacyName);
}

/// <summary>
/// Reads and writes the session cookie under <see cref="SessionCookie.Name"/> (chunked as <c>nameC1</c>, <c>nameC2</c>,
/// ... with the same prefix), falls back to the old cookie once, and expires the old cookie whenever it writes or
/// deletes the current one.
/// </summary>
internal sealed class SessionCookieManager : ICookieManager
{
    private readonly ChunkingCookieManager _inner = new();

    public string? GetRequestCookie(HttpContext context, string key)
    {
        if (key != AuthSetup.CookieName)
        {
            return _inner.GetRequestCookie(context, key);
        }

        var name = SessionCookie.Name(context);
        if (name == SessionCookie.LegacyName)
        {
            if (_inner.GetRequestCookie(context, name) is not { Length: > 0 } cookie)
            {
                return null;
            }
            var publicUrl = context.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl;
            if (Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) && portal.Scheme == Uri.UriSchemeHttps &&
                context.RequestServices.GetRequiredService<HomePort.Data.SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, context.RequestAborted)
                    .GetAwaiter().GetResult().RetireLegacySessionCookie)
            {
                return null;
            }
            return cookie;
        }

        // Request.Cookies ignores case, so a __HOST-homeport_session (which a browser checking the prefix case-sensitively
        // would let a sibling set) could pass for ours. Only cookies spelled with the exact prefix count, and any other
        // spelling is ignored rather than locking the real cookie out.
        if (_inner.GetRequestCookie(WithExactPrefixOnly(context), name) is { Length: > 0 } value)
        {
            return value;
        }

        var legacy = _inner.GetRequestCookie(context, SessionCookie.LegacyName);
        if (!string.IsNullOrEmpty(legacy))
        {
            if (context.RequestServices.GetRequiredService<HomePort.Data.SettingsStore>()
                .GetAsync<SigninSettings>(SigninSettings.Section, context.RequestAborted).GetAwaiter().GetResult().RetireLegacySessionCookie)
            {
                return null;
            }

            SessionCookie.NoteLegacy(context);
        }

        return legacy;
    }

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
    {
        if (key != AuthSetup.CookieName)
        {
            _inner.AppendResponseCookie(context, key, value, options);
            return;
        }

        // First, so deleting the old name never touches the cookie written next.
        ExpireLegacy(context);
        _inner.AppendResponseCookie(context, SessionCookie.Name(context), value, Current(context, options));
    }

    public void DeleteCookie(HttpContext context, string key, CookieOptions options)
    {
        if (key != AuthSetup.CookieName)
        {
            _inner.DeleteCookie(context, key, options);
            return;
        }

        _inner.DeleteCookie(context, SessionCookie.Name(context), Current(context, options));
        // After: ChunkingCookieManager.DeleteCookie drops earlier Set-Cookie fields of the name it deletes.
        ExpireLegacy(context);
    }

    // Host-only, always; Secure and Path=/ as the __Host- prefix requires.
    private static CookieOptions Current(HttpContext context, CookieOptions options)
    {
        var current = new CookieOptions(options) { Domain = null };
        if (SessionCookie.Name(context) == SessionCookie.SecureName)
        {
            current.Secure = true;
            current.Path = "/";
        }

        return current;
    }

    /// <summary>
    /// Expires an old <c>homeport_session</c> the request carries: on the shared cookie domain, and host-only when it
    /// isn't the current name (over http it is, and the current cookie stays).
    /// </summary>
    private void ExpireLegacy(HttpContext context)
    {
        if (!context.Request.Cookies.ContainsKey(SessionCookie.LegacyName))
        {
            return;
        }

        // Host-only first: deleting a name without a Domain drops every earlier Set-Cookie of it, the shared one too.
        if (SessionCookie.Name(context) != SessionCookie.LegacyName)
        {
            _inner.DeleteCookie(context, SessionCookie.LegacyName, LegacyOptions(null));
        }

        if (context.RequestServices.GetRequiredService<HomePortOptions>().CookieDomain is { } domain && !string.IsNullOrWhiteSpace(domain) &&
            !System.Net.IPAddress.TryParse(context.Request.Host.Host, out _))
        {
            _inner.DeleteCookie(context, SessionCookie.LegacyName, LegacyOptions(domain.Trim()));
        }
    }

    private static CookieOptions LegacyOptions(string? domain) =>
        new() { Domain = domain, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax };

    /// <summary>
    /// A stand-in request with only the cookies whose name starts with exactly <c>__Host-</c>, read from the raw header.
    /// The rest of the name may differ in case: the chunking cookie manager reads <c>nameC2</c> back ignoring case.
    /// </summary>
    private static DefaultHttpContext WithExactPrefixOnly(HttpContext context)
    {
        var pairs = context.Request.Headers.Cookie
            .SelectMany(header => (header ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(pair => pair.StartsWith(SessionCookie.SecurePrefix, StringComparison.Ordinal));
        var filtered = new DefaultHttpContext();
        filtered.Request.Headers.Cookie = string.Join("; ", pairs);
        return filtered;
    }
}
