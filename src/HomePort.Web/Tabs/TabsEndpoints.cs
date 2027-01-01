using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Tabs;

internal static class TabsEndpoints
{
    /// <summary>
    /// <c>POST</c> with JSON <c>{"url": "...", "tabId": 12}</c> (tabId optional): can that app be shown inside HomePort
    /// (<see cref="FrameCheck"/>)? Co-admins and up; under <c>/api</c> so a missing session is a 401, not a redirect.
    /// </summary>
    public const string FrameCheckPath = "/api/tabs/frame-check";

    /// <summary>
    /// <c>GET /api/tabs/{id}/reachable</c> (<c>?fresh=1</c> skips the kept answer): <c>{"state": "up"|"down"|"unknown"}</c>
    /// for an iframe tab the caller can see (<see cref="TabReachability"/>), 404 for any other id, 429 past the caller's limit.
    /// </summary>
    public static string ReachablePath(int tabId) => $"/api/tabs/{tabId.ToString(CultureInfo.InvariantCulture)}/reachable";

    /// <summary>
    /// <c>GET</c>: <c>{"12": "up"|"down"|"unknown"}</c> by tab id, for the tabs in the caller's menu with an up/down dot
    /// (<see cref="MenuTab.Health"/>). Only repeats what the gate's last round saw. portal.js asks once a minute, which
    /// doesn't keep a sign-in alive (<see cref="SessionCookie.CheckSlidingAsync"/>).
    /// </summary>
    public const string HealthPath = "/api/tabs/health";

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

                if (body.TabId is { } tabId && await AdminWrite.RunAsync(db, async () =>
                    {
                        await TabFrameHints.RecordAsync(db, settings, tabId, body.Url, portal, result.Verdict, http.RequestAborted);
                        return null;
                    }, http.RequestAborted) is { } gone)
                {
                    return Results.Json(new { message = SaveCheck.PageMessage }, statusCode: gone.Status);
                }

                return Results.Ok(new { verdict = result.Verdict.ToString().ToLowerInvariant(), message = result.Message, suggestNewWindow = result.SuggestNewWindow });
            })
            .RequireGroup(GroupLevels.CoAdmin);

        app.MapGet(HealthPath, async (HttpContext http) =>
        {
            var menu = await PortalMenu.GetAsync(http);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(menu.Tabs.Where(tab => tab.Health is not null)
                .ToDictionary(tab => tab.Tab.Id.ToString(CultureInfo.InvariantCulture), tab => StateName(tab.Health!.Value)));
        });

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

                // Only the address as stored decides what is contacted: one with variables ({domain} is the request's
                // Host, the others the caller's own values), a relative or a protocol-relative one would let the caller
                // pick the host, port or scheme, so those aren't checked and are unknown. Relative ones are HomePort's
                // own pages, which portal.js can look into anyway.
                var stored = (string.IsNullOrWhiteSpace(tab.Tab.Url) ? tab.Tab.LocalUrl : tab.Tab.Url)?.Trim();
                if (stored is null || stored.Contains('{', StringComparison.Ordinal) || !FrameCheck.IsCheckableUrl(stored, out var target))
                {
                    return Results.Ok(new { state = StateName(Reachability.Unknown) });
                }

                // Guests can't skip the kept answer: Try again is for people with an account to count against.
                var signedIn = menu.Caller.Id is not null;
                var caller = TabReachability.CallerKey(menu.Caller.Id, http.Connection.RemoteIpAddress);
                return await reachability.CheckAsync(id, target, caller, signedIn && fresh == "1", http.RequestAborted) is { } state
                    ? Results.Ok(new { state = StateName(state) })
                    : Results.Json(new { message = FrameCheckGate.LimitMessage }, statusCode: StatusCodes.Status429TooManyRequests);
            });
    }

    internal static string StateName(Reachability state) => state switch
    {
        Reachability.Up => "up",
        Reachability.Down => "down",
        Reachability.Off => "off",
        Reachability.Disabled => "disabled",
        _ => "unknown",
    };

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
