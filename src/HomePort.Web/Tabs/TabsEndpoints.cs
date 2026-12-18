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
                var url = TabUrls.Substitute(body.Url, TabUrlContext.For(http, null, null));
                var portal = new Uri($"{http.Request.Scheme}://{http.Request.Host}");
                if (await FrameCheckGate.RunAsync(http.RequestServices, CurrentUser.From(http), url, portal, http.RequestAborted) is not { } result)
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
