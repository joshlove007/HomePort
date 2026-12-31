using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Components.Layout;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The small, same-origin part of the bar for pages whose CSP won't let them fetch HomePort: the person's picture and
/// settings link. It never returns the launcher or other users' data, and never changes the app's CSP.
/// </summary>
internal static class BarProfile
{
    public const string ProfilePath = "/.homeport/bar-profile";
    public const string SignInPath = "/.homeport/bar-signin";
    private const string AvatarPath = "/.homeport/bar-avatar";

    public static bool IsRequest(PathString path) =>
        path.Equals(ProfilePath, StringComparison.OrdinalIgnoreCase) || path.Equals(AvatarPath, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(SignInPath, StringComparison.OrdinalIgnoreCase);

    public static async Task ServeAsync(HttpContext http, GateRoute route)
    {
        if (!route.InjectBar)
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            http.Response.Headers.Allow = "GET, HEAD";
            return;
        }

        var origin = $"{http.Request.Scheme}://{http.Request.Host.ToUriComponent()}";
        var basePath = route.PublicBase(http.Request.Scheme, http.Request.Host);
        var sentOrigin = http.Request.Headers.Origin.ToString();
        if (http.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site" ||
            (sentOrigin.Length > 0 && !string.Equals(sentOrigin, origin, StringComparison.OrdinalIgnoreCase)))
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        if (route.AppPath(http.Request.Path).Equals(SignInPath, StringComparison.OrdinalIgnoreCase))
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Redirect(route.HostOnlyCookie ? GateHandshake.StartUrl(http, route, basePath + "/") : SignInLinks.SignInUrl(http, basePath + "/"));
            return;
        }

        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.Vary = "Cookie";
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        var caller = await GateMiddleware.CallerAsync(http, route, http.RequestAborted);
        if (caller.UserId is not { } userId)
        {
            if (route.AppPath(http.Request.Path).Equals(AvatarPath, StringComparison.OrdinalIgnoreCase))
            {
                await GatePages.NotFoundAsync(http);
            }
            else
            {
                var hasCookie = route.HostOnlyCookie && GateHandshake.ReadCookie(http, GateHandshake.CookieName(http, GateHandshake.HostCookie)) is not null;
                bool? signedIn = route.HostOnlyCookie && !hasCookie ? null : false;
                var signInUrl = route.HostOnlyCookie ? basePath + SignInPath : SignInLinks.SignInUrl(http, basePath + "/");
                await http.Response.WriteAsJsonAsync(new { signedIn, signInUrl, theme = ThemeCookie.From(http) }, http.RequestAborted);
            }
            return;
        }

        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId && !u.Disabled).Select(u => new { u.Image }).FirstOrDefaultAsync(http.RequestAborted);
        if (user is null)
        {
            await GatePages.NotFoundAsync(http);
            return;
        }

        var files = http.RequestServices.GetRequiredService<AvatarFiles>();
        var options = http.RequestServices.GetRequiredService<HomePortOptions>();
        var local = LocalImage(user.Image, files, options);
        if (route.AppPath(http.Request.Path).Equals(AvatarPath, StringComparison.OrdinalIgnoreCase))
        {
            if (local is null || !File.Exists(local.Value.Path))
            {
                await GatePages.NotFoundAsync(http);
                return;
            }

            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (local.Value.File.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            }
            await Results.File(local.Value.Path, TabIcons.ContentType(local.Value.File), enableRangeProcessing: false).ExecuteAsync(http);
            return;
        }

        var portal = SignInLinks.PortalBase(http);
        var fallback = await PortalMenu.AvatarUrlAsync(http.RequestServices.GetRequiredService<SettingsStore>(), user.Image, http.RequestAborted);
        var avatar = local is { } image ? $"{basePath}{AvatarPath}?v={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(image.File)))[..12]}" :
            fallback is not null && Uri.TryCreate(new Uri(portal + "/"), fallback, out var address) && address.Scheme is "http" or "https" ? address.AbsoluteUri : null;
        await http.Response.WriteAsJsonAsync(new
        {
            signedIn = true,
            avatar,
            admin = GroupLevels.Allows(caller.GroupId, GroupLevels.CoAdmin) ? portal + "/admin" : null,
            theme = ThemeCookie.From(http),
        }, http.RequestAborted);
    }

    private static (string Path, string File)? LocalImage(string? image, AvatarFiles files, HomePortOptions options)
    {
        var value = image?.Trim().TrimStart('/');
        if (value is null)
        {
            return null;
        }
        var end = value.IndexOfAny(['?', '#']);
        if (end >= 0)
        {
            value = value[..end];
        }
        if (AvatarFiles.FileOf(value) is { } avatar)
        {
            return (Path.Combine(files.Folder, avatar), avatar);
        }
        const string tabs = "images/tabs/";
        if (value.StartsWith(tabs, StringComparison.Ordinal) && TabIcons.IsUploadFileName(value[tabs.Length..]))
        {
            var file = value[tabs.Length..];
            return (Path.Combine(options.ResolvedDataPath, "images", "tabs", file), file);
        }
        return null;
    }
}
