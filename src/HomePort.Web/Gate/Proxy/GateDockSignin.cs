using System.Text.Encodings.Web;
using HomePort.Web.Auth;
using HomePort.Web.Components.Layout;
using HomePort.Web.Components.Portal;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Where the gate sends a gated docked app's frame that has no sign-in on the app's host yet (§13.7). Someone signed in
/// to HomePort goes straight on through the handshake; anyone else gets HomePort's own, credential-free prompt.
/// </summary>
internal static class GateDockSignin
{
    public const string Path = "/gate/dock-signin";
    public const string SignalParameter = "dockSignedIn";
    public const string Channel = "homeport-dock-signin";

    public static string StartUrl(HttpContext http, GateRoute route, string? returnUrl)
    {
        var handshake = new Uri(GateHandshake.StartUrl(http, route, returnUrl));
        var state = QueryHelpers.ParseQuery(handshake.Query)["state"].ToString();
        return QueryHelpers.AddQueryString(SignInLinks.PortalBase(http) + Path, new Dictionary<string, string?>
        {
            ["app"] = DockRules.Number(route.Id), ["rd"] = returnUrl, ["state"] = state,
        });
    }

    public static async Task<IResult> PageAsync(HttpContext http)
    {
        if (!int.TryParse(http.Request.Query["app"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ||
            http.RequestServices.GetRequiredService<GateConfig>().Find(id) is not { HostOnlyCookie: true } route ||
            await DockGate.PairingAsync(http, route) is not { } pairing || pairing.App.GatedPaused || pairing.App.GatedChanged ||
            SafePath(pairing.App.Origin, http.Request.Query["rd"].ToString()) is not { } path ||
            !GateHandshake.IsState(http.Request.Query["state"].ToString()))
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "no-store";
        var rd = http.Request.Query["rd"].ToString();
        var state = http.Request.Query["state"].ToString();
        var looping = false;
        if (CurrentUser.From(http) is { IsSignedIn: true, SessionId: { } sessionId } && IsFrameOnThisSite(http.Request) &&
            Uri.TryCreate(SignInLinks.PortalBase(http), UriKind.Absolute, out var portal))
        {
            if (await GateHandshake.CallbackUrlAsync(http, route, portal, sessionId, state, rd, null, http.RequestAborted) is { } callback)
            {
                return Results.Redirect(callback);
            }

            looping = true;
        }

        var tab = QueryHelpers.AddQueryString(TabLink.Href(pairing.Tab.Name), new Dictionary<string, string?>
        {
            ["at"] = path, [SignalParameter] = "1",
        });
        var handshake = QueryHelpers.AddQueryString(GateHandshake.PortalPath, new Dictionary<string, string?>
        {
            ["app"] = DockRules.Number(id), ["state"] = state,
            ["rd"] = rd, [GateHandshake.DockReturnParameter] = tab,
        });
        var signin = QueryHelpers.AddQueryString(AuthSetup.SignInPath, AuthSetup.ReturnUrlParameter, handshake);
        var reload = pairing.App.Origin + path;
        // A plain address could be sent straight back to the tab, and so to this page.
        var outside = DockRules.Standalone(reload);
        var html = HtmlEncoder.Default;
        var name = html.Encode(pairing.Tab.Name);
        var (title, text, action) = looping
            ? ($"{name} can't keep you signed in", $"You're signed in to HomePort, but your browser didn't keep the cookie {name} needs. Allow cookies for {html.Encode(route.Host)}, then reload.",
                $"<a class=\"hp-button\" href=\"{html.Encode(outside)}\" target=\"_blank\" rel=\"noopener\">Open {name} in a new window</a>")
            : ("Sign in to HomePort", $"Then come back to {name}.",
                $"<a class=\"hp-button\" href=\"{html.Encode(signin)}\" target=\"_blank\" rel=\"noopener\">Sign in to HomePort</a>");
        var theme = SignInChrome.ThemeFrom(http.Request) is { } choice ? $" data-theme=\"{choice}\"" : string.Empty;
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
        http.Response.Headers.XFrameOptions = "SAMEORIGIN";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content($"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark"><title>{title}</title>
            <link rel="stylesheet" href="/app.css"><link rel="stylesheet" href="/signin.css"></head><body>
            <div class="hp-signin-page"{theme}><main class="hp-signin-main"><section class="hp-card hp-signin">
            <h1>{title}</h1><p class="hp-signin-intro">{text}</p>
            <div class="hp-signin-sso">{action}
            <button type="button" class="hp-signin-secondary" data-hp-dock-reload>{(looping ? "Reload" : "Finished? Reload")}</button></div>
            </section></main></div>
            <script src="/js/dock-gate-signin.js" data-reload="{html.Encode(reload)}" data-channel="{Channel}"></script></body></html>
            """, "text/html; charset=utf-8");
    }

    /// <summary>
    /// Only a frame on HomePort's own site runs the handshake by itself: the browser says so, and it counts every site the
    /// request came through, so another site's page can't start one. A window of its own gets the prompt.
    /// </summary>
    private static bool IsFrameOnThisSite(HttpRequest request) =>
        request.Headers["Sec-Fetch-Dest"] == "iframe" && request.Headers["Sec-Fetch-Mode"] == "navigate" &&
        request.Headers["Sec-Fetch-Site"].ToString() is "same-origin" or "same-site";

    private static string? SafePath(string origin, string? url) =>
        url is { Length: > 0 and <= 4000 } && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        DockRules.Origin(uri) == origin && !url.Any(char.IsControl) ? DockRules.Path(uri.PathAndQuery, origin) : null;
}
