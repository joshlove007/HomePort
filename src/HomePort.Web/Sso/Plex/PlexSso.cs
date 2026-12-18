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

    /// <summary>Signed-in hook: sets <c>mpt</c> for the new session when Plex SSO is on and the person linked Plex.</summary>
    public static Task OnSignedInAsync(SignInEvent signIn, CancellationToken cancellationToken) =>
        SetCookieAsync(signIn.Http, signIn.User.Id, cancellationToken);

    /// <summary>Sets <c>mpt</c> to <paramref name="userId"/>'s linked token, for as long as the caller's session lasts.</summary>
    public static async Task SetCookieAsync(HttpContext http, int userId, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        if (!(await services.GetRequiredService<SettingsStore>().GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, cancellationToken)).Enabled ||
            CurrentUser.From(http) is not { SessionId: { } sessionId } caller || caller.Id != userId)
        {
            return;
        }

        var token = await services.GetRequiredService<SecretStore>().GetAsync(PlexSsoSettings.TokenSecretName(userId), cancellationToken);
        if (!PlexTvClient.IsTokenShaped(token))
        {
            return;
        }

        var expires = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.Expires)
            .FirstOrDefaultAsync(cancellationToken);
        if (expires is { } until)
        {
            CompatCookies.Append(http, TokenCookie, token!, new DateTimeOffset(until, TimeSpan.Zero), scriptReadable: true);
        }
    }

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
        var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl;
        var root = string.IsNullOrWhiteSpace(publicUrl)
            ? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}"
            : publicUrl.Trim().TrimEnd('/');
        return root + CallbackPath;
    }

    /// <summary>The account page with a status for the Plex section, for example <c>linked</c>.</summary>
    public static string AccountPageWith(string status) => $"{AccountPage}?plex={status}#plex";
}
