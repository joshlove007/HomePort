using HomePort.Web.Dock;

namespace HomePort.Web.Gate.Proxy;

/// <summary>The gate's own preflight and refusal CORS for snapshots of a gated Dock pairing (§13.7).</summary>
internal static class GateDockCors
{
    public static bool IsPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method) && (request.Headers.ContainsKey("Origin") ||
        request.Headers.ContainsKey("Access-Control-Request-Method") || request.Headers.ContainsKey("Access-Control-Request-Headers"));

    public static async Task<bool> PreflightAsync(HttpContext http, GateRoute route)
    {
        if (!IsPreflight(http.Request) || await DockGate.PairingAsync(http, route) is not { } pairing ||
            pairing.App.GatedPaused || pairing.App.GatedChanged || !Matches(http.Request, pairing.Manifest, pairing.App, out var origin))
        {
            return false;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
        http.Response.Headers.CacheControl = "no-store";
        Allow(http, origin);
        return true;
    }

    public static async Task RefusalAsync(HttpContext http, GateRoute route)
    {
        if (!HttpMethods.IsGet(http.Request.Method) || http.Response.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden) ||
            await DockGate.PairingAsync(http, route) is not { } pairing || pairing.App.GatedPaused || pairing.App.GatedChanged ||
            !Granted(http.Request, pairing.Manifest, pairing.App, out var origin))
        {
            return;
        }

        Allow(http, origin);
    }

    private static bool Matches(HttpRequest request, DockManifest manifest, DockApp app, out string origin)
    {
        origin = string.Empty;
        return Granted(request, manifest, app, out origin) &&
            (!request.QueryString.HasValue || request.Path.Value == manifest.StatusPath && DockRules.Tokens(app.Grants).Contains("status")) &&
            request.Headers["Access-Control-Request-Method"] is ["GET"] &&
            request.Headers["Access-Control-Request-Headers"] is [{ } headers] &&
            headers.Split(',').Select(value => value.Trim()).SequenceEqual(["dock-request"], StringComparer.OrdinalIgnoreCase);
    }

    private static bool Granted(HttpRequest request, DockManifest manifest, DockApp app, out string origin)
    {
        origin = string.Empty;
        if (request.Headers.Origin is not [var value] || request.HttpContext.RequestServices.GetRequiredService<GateConfig>().PortalOrigin is not { } portal ||
            value != portal)
        {
            return false;
        }

        var path = request.Path.Value;
        var grants = DockRules.Tokens(app.Grants);
        if ((path is not null && path == manifest.StatusPath && grants.Contains("status")) ||
            (path is not null && path == manifest.BadgesPath && grants.Contains("badge")))
        {
            origin = portal;
            return true;
        }

        return false;
    }

    private static void Allow(HttpContext http, string origin)
    {
        http.Response.Headers.AccessControlAllowOrigin = origin;
        http.Response.Headers.AccessControlAllowCredentials = "true";
        http.Response.Headers.AccessControlAllowMethods = "GET";
        http.Response.Headers.AccessControlAllowHeaders = "Dock-Request";
        http.Response.Headers.Vary = "Origin";
    }
}
