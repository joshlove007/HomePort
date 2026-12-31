using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The pages the gate shows on a gated host instead of the app: no access, maintenance, app unreachable. Plain
/// self-contained HTML with its own strict headers (HomePort's usual ones are removed for proxied responses).
/// </summary>
internal static class GatePages
{
    /// <summary>
    /// The link opens HomePort in the whole window, not inside the tab that shows this page. A docked app's frame may never
    /// do that (its sandbox), and HomePort's menu is around it, so there the page has no link.
    /// </summary>
    public static async Task ForbiddenAsync(HttpContext http, string portal)
    {
        var docked = http.Request.Headers["Sec-Fetch-Dest"] == "iframe" && GateMiddleware.Route(http) is { } route &&
                     await Dock.DockGate.PairingAsync(http, route) is not null;
        await WriteAsync(http, StatusCodes.Status403Forbidden, "No access",
            "You're signed in, but your account isn't allowed to open this app. Ask an administrator if you need it.",
            docked ? null : portal, "Back to HomePort", wholeWindow: true);
    }

    public static Task LanOnlyAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status403Forbidden, "Only on the local network",
            "This can only be opened from the local network.", null, null);

    public static Task MaintenanceAsync(HttpContext http, GateRoute route) =>
        WriteAsync(http, StatusCodes.Status503ServiceUnavailable, "Down for maintenance",
            string.IsNullOrWhiteSpace(route.MaintenanceMessage) ? "This app is down for maintenance. Please try again later." : route.MaintenanceMessage, null, null);

    public static Task UnavailableAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status503ServiceUnavailable, "App unavailable",
            "HomePort couldn't reach this app just now. It may be restarting; please try again in a minute.", "/", "Try again");

    public static Task HandshakeFailedAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status400BadRequest, "Sign-in link expired",
            "That sign-in link was already used or has expired.", "/", "Try again");

    public static Task NotFoundAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status404NotFound, "Not found", "There's nothing here.", null, null);

    /// <summary>The path may lead out of the app (<see cref="GatePaths.Refuses"/>).</summary>
    public static Task BadPathAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status400BadRequest, "This address can't be opened", "Check the address, or open the app from its first page.", null, null);

    public static Task ErrorAsync(HttpContext http) =>
        WriteAsync(http, StatusCodes.Status500InternalServerError, "Something went wrong", "HomePort couldn't open this app. Please try again.", "/", "Try again");

    /// <summary>Gate answers for scripts and APIs (not a browser asking for a page): the status alone.</summary>
    public static void Status(HttpContext http, int status)
    {
        Clear(http);
        http.Response.StatusCode = status;
        http.Response.Headers.CacheControl = "no-store";
    }

    private static async Task WriteAsync(HttpContext http, int status, string title, string message, string? link, string? linkText, bool wholeWindow = false)
    {
        Clear(http);
        var response = http.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        var headers = response.Headers;
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'unsafe-inline'; frame-ancestors {await FrameAncestorsAsync(http)}; base-uri 'none'; form-action 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        if (GateMiddleware.Route(http) is { } route)
        {
            await GateDockCors.RefusalAsync(http, route);
        }
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            headers.RetryAfter = "60";
        }

        var html = HtmlEncoder.Default;
        var body = new StringBuilder()
            .Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<title>").Append(html.Encode(title)).Append(" · HomePort</title>")
            .Append("<style>body{font-family:system-ui,sans-serif;background:#0f172a;color:#e2e8f0;display:grid;place-items:center;min-height:100vh;margin:0}")
            .Append("main{max-width:32rem;padding:2rem;text-align:center}h1{font-size:1.5rem}a{color:#5eead4}</style></head><body><main>")
            .Append("<h1>").Append(html.Encode(title)).Append("</h1><p>").Append(html.Encode(message)).Append("</p>");
        if (link is not null && linkText is not null)
        {
            body.Append("<p><a href=\"").Append(html.Encode(link)).Append(wholeWindow ? "\" target=\"_top\">" : "\">").Append(html.Encode(linkText)).Append("</a></p>");
        }

        body.Append("<p><small>").Append((int)status).Append(' ').Append(html.Encode(ReasonPhrase(status))).Append("</small></p></main></body></html>");
        if (!HttpMethods.IsHead(http.Request.Method))
        {
            await response.WriteAsync(body.ToString(), http.RequestAborted);
        }
    }

    /// <summary>
    /// <c>'self'</c> and HomePort's own origin (from <c>PublicUrl</c>, nothing else): the portal shows apps in iframe tabs,
    /// so these pages must be allowed in that frame too.
    /// </summary>
    internal static string FrameAncestors(HttpContext http) =>
        Uri.TryCreate(http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http), UriKind.Absolute, out var portal) &&
        portal.Scheme is "http" or "https"
            ? $"'self' {portal.GetLeftPart(UriPartial.Authority)}"
            : "'self'";

    private static async Task<string> FrameAncestorsAsync(HttpContext http)
    {
        if (http.Features.Get<IExceptionHandlerFeature>() is not null && GateMiddleware.Route(http) is not null)
        {
            return http.RequestServices.GetRequiredService<GateConfig>().PortalOrigin ?? "'none'";
        }
        if (GateMiddleware.Route(http) is { } route && await Dock.DockGate.PairingAsync(http, route) is not null)
        {
            return http.RequestServices.GetRequiredService<GateConfig>().PortalOrigin ?? "'none'";
        }

        return FrameAncestors(http);
    }

    private static string ReasonPhrase(int status) => Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } phrase
        ? phrase
        : ((HttpStatusCode)status).ToString();

    private static void Clear(HttpContext http)
    {
        if (!http.Response.HasStarted)
        {
            http.Response.Clear();
        }
    }
}
