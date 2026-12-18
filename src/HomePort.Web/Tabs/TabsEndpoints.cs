using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Tabs;

internal static class TabsEndpoints
{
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
    }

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
