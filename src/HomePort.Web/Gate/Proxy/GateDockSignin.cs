using System.Text.Encodings.Web;
using HomePort.Web.Auth;
using HomePort.Web.Components.Portal;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Gate.Proxy;

/// <summary>The host's own, credential-free framed sign-in prompt for a gated Dock pairing (§13.7).</summary>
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

        var tab = QueryHelpers.AddQueryString(TabLink.Href(pairing.Tab.Name), new Dictionary<string, string?>
        {
            ["at"] = path, [SignalParameter] = "1",
        });
        var handshake = QueryHelpers.AddQueryString(GateHandshake.PortalPath, new Dictionary<string, string?>
        {
            ["app"] = DockRules.Number(id), ["state"] = http.Request.Query["state"].ToString(),
            ["rd"] = http.Request.Query["rd"].ToString(), [GateHandshake.DockReturnParameter] = tab,
        });
        var signin = QueryHelpers.AddQueryString(AuthSetup.SignInPath, AuthSetup.ReturnUrlParameter, handshake);
        var reload = pairing.App.Origin + path;
        var html = HtmlEncoder.Default;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
        http.Response.Headers.XFrameOptions = "SAMEORIGIN";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content($"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Sign in to HomePort</title><link rel="stylesheet" href="/app.css"></head><body>
            <main class="hp-card"><h1>Sign in to HomePort</h1><p>Then come back to {html.Encode(pairing.Tab.Name)}.</p>
            <p><a class="hp-button" href="{html.Encode(signin)}" target="_blank" rel="noopener">Sign in to HomePort</a></p>
            <p><button type="button" class="hp-button-outlined" data-hp-dock-reload>Finished? Reload</button></p></main>
            <script src="/js/dock-gate-signin.js" data-reload="{html.Encode(reload)}" data-channel="{Channel}"></script></body></html>
            """, "text/html; charset=utf-8");
    }

    private static string? SafePath(string origin, string? url) =>
        url is { Length: > 0 and <= 4000 } && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        DockRules.Origin(uri) == origin && !url.Any(char.IsControl) ? DockRules.Path(uri.PathAndQuery, origin) : null;
}
