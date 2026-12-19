using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

internal static class TabsEndpoints
{
    /// <summary>
    /// <c>POST</c> with JSON <c>{"url": "...", "tabId": 12}</c> (tabId optional): can that app be shown inside HomePort
    /// (<see cref="FrameCheck"/>)? Co-admins and up; under <c>/api</c> so a missing session is a 401, not a redirect.
    /// </summary>
    public const string FrameCheckPath = "/api/tabs/frame-check";

    /// <summary>
    /// <c>GET /api/tabs/{id}/reachable</c> (<c>?fresh=1</c> skips the kept answer): <c>{"up": true|false}</c> for an iframe
    /// tab the caller can see (<see cref="TabReachability"/>), 404 for any other id, 429 past the caller's limit.
    /// </summary>
    public static string ReachablePath(int tabId) => $"/api/tabs/{tabId.ToString(CultureInfo.InvariantCulture)}/reachable";

    /// <summary>
    /// Serves uploaded tab and category icons from <c>&lt;DataPath&gt;/images/tabs</c> (to everyone, like the menu) and
    /// imported avatars from <c>&lt;DataPath&gt;/images/avatars</c> (signed-in users only).
    /// </summary>
    public static void MapTabsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(TabIcons.UploadPath + "{file}", (string file, HttpContext http, HomePortOptions options) =>
            ServeImage("tabs", file, "public, max-age=3600", http, options));

        app.MapGet(TabIcons.AvatarPath + "{file}", (string file, HttpContext http, HomePortOptions options) =>
                ServeImage("avatars", file, "private, max-age=3600", http, options))
            .RequireGroup(GroupLevels.AnySignedIn);

        // A JSON body only: another site's page can't send one without a CORS preflight, which HomePort never allows.
        // With a tabId whose saved address is the one checked, the result is kept for the portal (TabFrameHints).
        app.MapPost(FrameCheckPath, async (FrameCheckRequest body, HttpContext http, HomePortDb db, SettingsStore settings) =>
            {
                var portal = new Uri($"{http.Request.Scheme}://{http.Request.Host}");
                var komga = http.Request.Cookies[PortalMenu.KomgaCookie];
                if (await FrameCheckGate.RunAsync(http.RequestServices, CurrentUser.From(http), body.Url, portal, komga, http.RequestAborted) is not { } result)
                {
                    return Results.Json(new { message = FrameCheckGate.LimitMessage }, statusCode: StatusCodes.Status429TooManyRequests);
                }

                if (body.TabId is { } tabId &&
                    await db.Tabs.AsNoTracking().Where(t => t.Id == tabId).Select(t => t.Url).FirstOrDefaultAsync(http.RequestAborted) is { } saved &&
                    saved.Trim() == body.Url?.Trim())
                {
                    await TabFrameHints.RecordAsync(db, settings, tabId, saved, result.Verdict, http.RequestAborted);
                }

                return Results.Ok(new { verdict = result.Verdict.ToString().ToLowerInvariant(), message = result.Message, suggestNewWindow = result.SuggestNewWindow });
            })
            .RequireGroup(GroupLevels.CoAdmin);

        // Anyone who can see the tab, guests included; only its own address is ever contacted. A GET another site can
        // trigger but not read, and the limit and the kept answers keep that cheap.
        app.MapGet("/api/tabs/{id:int}/reachable", async (int id, string? fresh, HttpContext http, TabReachability reachability) =>
            {
                var menu = await PortalMenu.GetAsync(http);
                if (menu.PortalTabs.FirstOrDefault(tab => tab.Tab.Id == id && tab.Kind == TabKind.Iframe) is not { } tab)
                {
                    return Results.NotFound();
                }

                http.Response.Headers.CacheControl = "no-store";
                var page = new Uri($"{http.Request.Scheme}://{http.Request.Host}/");

                // A page on HomePort itself is one portal.js can look into; nothing to ask.
                if (!Uri.TryCreate(page, tab.Url, out var resolved) || !FrameCheck.IsCheckableUrl(resolved.AbsoluteUri, out var target) ||
                    string.Equals(target.GetLeftPart(UriPartial.Authority), page.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Ok(new { up = true });
                }

                var caller = menu.Caller.Id is { } userId
                    ? $"user:{userId.ToString(CultureInfo.InvariantCulture)}"
                    : $"address:{http.Connection.RemoteIpAddress}";
                return await reachability.IsUpAsync(id, target, caller, fresh == "1", http.RequestAborted) is { } up
                    ? Results.Ok(new { up })
                    : Results.Json(new { message = FrameCheckGate.LimitMessage }, statusCode: StatusCodes.Status429TooManyRequests);
            });
    }

    internal sealed record FrameCheckRequest(string? Url, int? TabId = null);


    private static IResult ServeImage(string folderName, string file, string cacheControl, HttpContext http, HomePortOptions options)
    {
        // Only plain image file names: no paths, no other file types, so nothing else in the data folder is reachable.
        if (!TabIcons.IsUploadFileName(file))
        {
            return Results.NotFound();
        }

        var folder = Path.GetFullPath(Path.Combine(options.ResolvedDataPath, "images", folderName));
        var path = Path.GetFullPath(Path.Combine(folder, file));
        if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path))
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = cacheControl;
        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            // An uploaded SVG opened on its own must not run scripts on HomePort's origin.
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
        }

        return Results.File(path, TabIcons.ContentType(file), enableRangeProcessing: false);
    }
}
