using HomePort.Data;
using HomePort.Integrations.PlexTv;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Sso.Plex;

/// <summary>
/// Plex single sign-on (docs/spec/auth-and-sso.md §7.1, docs/sso.md). Each person links their Plex account once with
/// plex.tv's PIN sign-in; HomePort keeps that token encrypted as <c>users.&lt;id&gt;.plexToken</c>. While Plex SSO is on,
/// every sign-in sets the script-readable <c>mpt</c> cookie with it, and the portal page copies that into
/// <c>localStorage.myPlexAccessToken</c>, which Plex Web reads. That only helps when Plex Web is served under HomePort's
/// own origin: a browser keeps localStorage per origin.
/// </summary>
internal static class PlexSso
{
    public const string TokenCookie = "mpt";
    public const string AccountPage = "/account/security";
    public const string LinkPath = "/account/plex/link";
    public const string CallbackPath = "/account/plex/callback";
    public const string UnlinkPath = "/account/plex/unlink";

    /// <summary>The page a sign-in returns through, so the portal script can hand the token to Plex Web first.</summary>
    public const string ContinuePath = "/sso/plex/continue";

    /// <summary>
    /// Signed-in hook: sets <c>mpt</c> for the new session when Plex SSO is on and the person linked Plex. Once Plex SSO
    /// has ever been configured (its settings section exists, on or off), every redirect to a HomePort path (the sign-in
    /// flows' already-checked return URL) goes through <see cref="ContinuePath"/>. Its portal script then hands the new
    /// token to Plex Web, or removes one it stored for an earlier person (whose <c>mpt</c> may have expired or been
    /// deleted already), before, say, <c>/plex/web/</c> loads. An incoming <c>mpt</c> or a failing lookup routes there
    /// too. A HomePort that never had Plex SSO configured never stored a token, so its sign-ins go straight on.
    /// </summary>
    public static async Task OnSignedInAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        var http = signIn.Http;
        var routed = false;
        if (http.Request.Cookies.ContainsKey(TokenCookie))
        {
            RouteRedirectThroughContinue(http);
            routed = true;
        }

        try
        {
            if (!routed && await WasConfiguredAsync(http, cancellationToken))
            {
                RouteRedirectThroughContinue(http);
                routed = true;
            }
        }
        catch when (!routed)
        {
            RouteRedirectThroughContinue(http);
            throw;
        }

        // Only sets a token while Plex SSO is on, so the section exists and the redirect is routed already.
        await SetCookieAsync(http, signIn.User.Id, cancellationToken);
    }

    private static Task<bool> WasConfiguredAsync(HttpContext http, CancellationToken cancellationToken) =>
        http.RequestServices.GetRequiredService<HomePortDb>().Settings.AsNoTracking().AnyAsync(s => s.Name == PlexSsoSettings.Section, cancellationToken);

    /// <summary>
    /// Sets <c>mpt</c> to <paramref name="userId"/>'s linked token, for as long as the caller's session lasts, and returns
    /// true. An <c>mpt</c> the browser still has is deleted first, before anything is looked up, so neither a person
    /// without a token nor a failing lookup carries an earlier person's token into this session.
    /// </summary>
    public static async Task<bool> SetCookieAsync(HttpContext http, int userId, CancellationToken cancellationToken)
    {
        if (http.Request.Cookies.ContainsKey(TokenCookie))
        {
            CompatCookies.Delete(http, TokenCookie);
        }

        if (await TokenAndExpiryAsync(http, userId, cancellationToken) is not { } cookie)
        {
            return false;
        }

        // Written after the deletion above, so the browser ends up with this value.
        CompatCookies.Append(http, TokenCookie, cookie.Token, cookie.Expires, scriptReadable: true);
        return true;
    }

    /// <summary>
    /// The local path a sign-in may go on to from <see cref="ContinuePath"/>: only a page on HomePort, never the continue page itself.
    /// </summary>
    public static string ContinueTarget(HttpRequest request, string? returnUrl) =>
        returnUrl is not null && ReturnUrls.IsLocalPath(returnUrl) && !IsContinuePage(returnUrl)
            ? ReturnUrls.PageOrHome(request, returnUrl)
            : "/";

    // The sign-in flows decide the redirect after the hooks run, so rewrite it as the response starts. Blazor makes the
    // Location absolute on this host. Only a redirect to exactly the continue page itself is left alone: anything else,
    // /signin/continue included (it redirects local targets without rendering a page), goes through it.
    private static void RouteRedirectThroughContinue(HttpContext http) =>
        http.Response.OnStarting(() =>
        {
            var response = http.Response;
            if (response.StatusCode is >= 300 and < 400 && LocalPathOf(http, response.Headers.Location.ToString()) is { } path &&
                !IsContinuePage(path))
            {
                response.Headers.Location = $"{ContinuePath}?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(path)}";
            }

            return Task.CompletedTask;
        });

    /// <summary>
    /// True only when <paramref name="localPath"/>'s path (before any query or fragment) is exactly
    /// <see cref="ContinuePath"/>: dot segments, encoded characters or extra segments don't count.
    /// </summary>
    internal static bool IsContinuePage(string localPath)
    {
        var end = localPath.IndexOfAny(['?', '#']);
        var path = end < 0 ? localPath : localPath[..end];
        return string.Equals(path, ContinuePath, StringComparison.OrdinalIgnoreCase);
    }

    private static string? LocalPathOf(HttpContext http, string location)
    {
        if (ReturnUrls.IsLocalPath(location))
        {
            return location;
        }

        return Uri.TryCreate(location, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               string.Equals(uri.Authority, http.Request.Authority(), StringComparison.OrdinalIgnoreCase) &&
               ReturnUrls.IsLocalPath(uri.PathAndQuery + uri.Fragment)
            ? uri.PathAndQuery + uri.Fragment
            : null;
    }

    private static async Task<(string Token, DateTimeOffset Expires)?> TokenAndExpiryAsync(HttpContext http, int userId, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        if (!await IsEnabledAsync(http, cancellationToken) ||
            CurrentUser.From(http) is not { SessionId: { } sessionId } caller || caller.Id != userId)
        {
            return null;
        }

        var token = await services.GetRequiredService<SecretStore>().GetAsync(PlexSsoSettings.TokenSecretName(userId), cancellationToken);
        if (!PlexTvClient.IsTokenShaped(token))
        {
            return null;
        }

        var expires = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.Expires)
            .FirstOrDefaultAsync(cancellationToken);
        return expires is { } until ? (token!, new DateTimeOffset(until, TimeSpan.Zero)) : null;
    }

    /// <summary>
    /// Middleware, after authentication: a browser that still sends <c>mpt</c> while nobody is signed in (the session was
    /// revoked, expired, or its account locked or disabled) or while Plex SSO is off gets it deleted.
    /// </summary>
    public static async Task ClearStaleCookieAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Cookies.ContainsKey(TokenCookie) &&
            (!CurrentUser.From(http).IsSignedIn || !await IsEnabledAsync(http, http.RequestAborted)))
        {
            CompatCookies.Delete(http, TokenCookie);
        }

        await next(http);
    }

    /// <summary>
    /// What the portal layout puts in <c>data-plex-sso</c>: "1" for a signed-in person while Plex SSO is on, so the page
    /// script copies <c>mpt</c> into Plex Web's storage only then (and removes its copy otherwise).
    /// </summary>
    public static async Task<string?> PortalFlagAsync(HttpContext http) =>
        CurrentUser.From(http).IsSignedIn && await IsEnabledAsync(http, http.RequestAborted) ? "1" : null;

    private static async Task<bool> IsEnabledAsync(HttpContext http, CancellationToken cancellationToken) =>
        (await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, cancellationToken)).Enabled;

    /// <summary>Signing-out hook (and unlinking): deletes <c>mpt</c> wherever <see cref="SetCookieAsync"/> puts it.</summary>
    public static Task ClearCookieAsync(HttpContext http, User? user, CancellationToken cancellationToken)
    {
        CompatCookies.Delete(http, TokenCookie);
        return Task.CompletedTask;
    }

    /// <summary>
    /// How Plex knows this install: Organizr's install <c>uuid</c> (docs/spec/settings.md), the same value the compat
    /// session cookie is named after.
    /// </summary>
    public static async Task<string> ClientIdAsync(HttpContext http, CancellationToken cancellationToken) =>
        (await http.RequestServices.GetRequiredService<CompatKeys>().GetCookieNameAsync(cancellationToken))[CompatKeys.CookiePrefix.Length..];

    /// <summary>Where plex.tv sends the browser back to: <c>PublicUrl</c> when set, else the address this request came to.</summary>
    public static string CallbackUrl(HttpContext http)
    {
        var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http);
        var root = string.IsNullOrWhiteSpace(publicUrl)
            ? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}"
            : publicUrl.Trim().TrimEnd('/');
        return root + CallbackPath;
    }

    /// <summary>The account page with a status for the Plex section, for example <c>linked</c>.</summary>
    public static string AccountPageWith(string status) => $"{AccountPage}?plex={status}#plex";
}
