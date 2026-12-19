using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Layout;
using HomePort.Web.Hosting;

namespace HomePort.Web.Homepage.Widgets.CustomHtml;

/// <summary>
/// How a custom HTML block reaches the page without being able to touch HomePort. Organizr pastes the admin's HTML and
/// scripts straight into its own page; HomePort never does. The block is its own document at
/// <c>/homepage/customhtml/&lt;type&gt;</c>, shown in an <c>&lt;iframe sandbox&gt;</c> and served with a
/// <c>Content-Security-Policy: sandbox</c>, never with <c>allow-same-origin</c>. Either one alone gives the document an
/// opaque origin: whatever runs in it can't read HomePort's cookies, storage or pages, call HomePort as the viewer
/// (its cookies are SameSite and the homepage routes want a header a frame can't send), or navigate the portal away
/// (no <c>allow-top-navigation</c>). Opening the URL directly is sandboxed too. Scripts, inline event handlers and
/// <c>javascript:</c> links don't run at all unless an admin allows scripts for that block, and then still only inside
/// that opaque origin. Links open in a new tab (<c>allow-popups-to-escape-sandbox</c>), images, styles, fonts, media and
/// nested frames load from any http(s) address, and forms are off.
/// </summary>
internal static class CustomHtmlFrame
{
    public const string FramePath = "/homepage/customhtml/";

    /// <summary>The iframe's <c>sandbox</c> attribute for a block.</summary>
    public static string Sandbox(bool allowScripts) =>
        allowScripts ? "allow-scripts allow-popups allow-popups-to-escape-sandbox" : "allow-popups allow-popups-to-escape-sandbox";

    /// <summary>
    /// The block document's own policy, which replaces HomePort's for that response. It may be framed wherever HomePort
    /// itself may (<c>HomePort:FrameAncestors</c>), since its frame sits in HomePort's page.
    /// </summary>
    public static string ContentSecurityPolicy(bool allowScripts, IEnumerable<string> frameAncestors) =>
        $"sandbox {Sandbox(allowScripts)}; " +
        "default-src 'none'; " +
        (allowScripts ? "script-src 'unsafe-inline' http: https:; connect-src http: https:; " : "script-src 'none'; ") +
        "style-src 'unsafe-inline' http: https:; " +
        "img-src http: https: data:; " +
        "font-src http: https: data:; " +
        "media-src http: https:; " +
        "frame-src http: https:; " +
        "form-action 'none'; " +
        "base-uri 'none'; " +
        "frame-ancestors " + string.Join(' ', ["'self'", .. frameAncestors.Select(SecurityHeaders.NormalizeOrigin)]);

    /// <summary>The frame's address, relative to the page's base, with a version that changes whenever the block does.</summary>
    public static string Url(string type, CustomHtmlSettings settings) => $"{FramePath[1..]}{type}?v={Version(settings)}";

    /// <summary>
    /// The block as a document. Its HTML goes in as written: the sandbox and the policy, not escaping, keep it away from
    /// HomePort. With scripts allowed, a small script tells the card the content's height so the frame fits it.
    /// </summary>
    public static string Document(CustomHtmlSettings settings, string? theme)
    {
        var scheme = theme is "light" or "dark" ? theme : "light dark";
        var style = ":root{color-scheme:" + scheme + "}html,body{margin:0;background:transparent}" +
            "body{font:15px/1.5 Inter,system-ui,-apple-system,'Segoe UI',sans-serif;overflow-wrap:anywhere}img,video,iframe,svg{max-width:100%}";
        var resize = settings.AllowScripts
            ? "<script>(()=>{const post=()=>parent.postMessage({homeportCustomHtmlHeight:Math.ceil(document.documentElement.getBoundingClientRect().height)},'*');" +
              "addEventListener('load',post);if('ResizeObserver' in window){new ResizeObserver(post).observe(document.documentElement);}post();})();</script>"
            : string.Empty;
        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <base target="_blank">
            <title>Custom HTML</title>
            <style>{{style}}</style>
            {{resize}}
            </head>
            <body>
            {{settings.Html}}
            </body>
            </html>
            """;
    }

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(FramePath + "{type}", ServeAsync);
        app.MapGet(FramePath + "{type}/preview", PreviewAsync).RequireGroup(GroupLevels.CoAdmin);
    }

    /// <summary>The block for a viewer: the same gate as its card (switched on, the viewer's group, some HTML saved).</summary>
    internal static async Task<IResult> ServeAsync(string type, HttpContext http, HomepageWidgets widgets)
    {
        if (Widget(widgets, type) is not { } widget)
        {
            return Refused(http, StatusCodes.Status404NotFound);
        }

        var caller = CurrentUser.From(http);
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, caller.GroupId);
        if (failure is not null)
        {
            return Refused(http, failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status);
        }

        return Serve(http, await CustomHtmlWidget.ReadSavedAsync(context!));
    }

    /// <summary>What a block shows with its saved settings, whether it's switched on or not, for the settings page.</summary>
    internal static async Task<IResult> PreviewAsync(string type, HttpContext http, HomepageWidgets widgets, SettingsStore settings)
    {
        if (Widget(widgets, type) is not { } widget)
        {
            return Refused(http, StatusCodes.Status404NotFound);
        }

        return Serve(http, await settings.GetAsync<CustomHtmlSettings>(widget.SettingsSection, http.RequestAborted));
    }

    private static HomepageWidgetInfo? Widget(HomepageWidgets widgets, string type) =>
        CustomHtmlSettings.BlockOf(type) is not null && widgets.Find(type) is { } widget && widget.Type == type ? widget : null;

    private static IResult Serve(HttpContext http, CustomHtmlSettings settings)
    {
        Headers(http, settings.AllowScripts);
        return Results.Content(Document(settings, SignInChrome.ThemeFrom(http.Request)), "text/html; charset=utf-8");
    }

    // An empty document, sandboxed like the real one, so a refusal can't be used to show anything either.
    private static IResult Refused(HttpContext http, int status)
    {
        Headers(http, allowScripts: false);
        return Results.Content("<!DOCTYPE html><title>Custom HTML</title>", "text/html; charset=utf-8", statusCode: status);
    }

    private static void Headers(HttpContext http, bool allowScripts)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy(allowScripts, http.RequestServices.GetRequiredService<HomePortOptions>().FrameAncestors);
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
    }

    internal static string Version(CustomHtmlSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{settings.AllowScripts}|{settings.Html}")))[..12];
}
