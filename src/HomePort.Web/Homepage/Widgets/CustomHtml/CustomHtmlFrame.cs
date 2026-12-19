using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
/// nested frames load from any http(s) address, and forms are off. A block whose scripts may not run gets a hidden
/// measuring copy at <c>&lt;type&gt;?size=1</c> (<see cref="SizerDocument"/>) whose policy only runs HomePort's height
/// script, so its card fits the content while the block's own frame stays exactly as strict.
/// </summary>
internal static partial class CustomHtmlFrame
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
    /// The measuring copy of a block whose own scripts may not run (<see cref="SizerDocument"/>), with the same version.
    /// The same address as the block's frame plus a query parameter, so relative addresses in the block resolve
    /// against the same directory in both.
    /// </summary>
    public static string SizerUrl(string type, CustomHtmlSettings settings) => $"{FramePath[1..]}{type}?{SizerQuery}=1&v={Version(settings)}";

    /// <summary>The query parameter that asks for the measuring copy (<c>?size=1</c>).</summary>
    public const string SizerQuery = "size";

    /// <summary>The iframe's <c>sandbox</c> attribute for the measuring copy: scripts, and nothing else.</summary>
    public const string SizerSandbox = "allow-scripts";

    // Tells the card the content's height. The only script the measuring copy's policy lets run (by its hash).
    private const string ResizeScript =
        "(()=>{const post=()=>parent.postMessage({homeportCustomHtmlHeight:Math.ceil(document.documentElement.getBoundingClientRect().height)},'*');" +
        "addEventListener('load',post);if('ResizeObserver' in window){new ResizeObserver(post).observe(document.documentElement);}post();})();";

    private static readonly string ResizeScriptHash = "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(ResizeScript))) + "'";

    /// <summary>
    /// The measuring copy's policy. Its sandbox allows scripts, but the policy only runs HomePort's height script (by
    /// hash): the block's own scripts, event handlers and <c>javascript:</c> links stay off, as in the block's frame.
    /// It loads nothing that could run code (no frames or plugins), can't fetch, open windows or send forms, and the
    /// block's <c>&lt;meta&gt;</c> tags are disarmed so it can't navigate itself (<see cref="SizerDocument"/>).
    /// </summary>
    public static string SizerContentSecurityPolicy(IEnumerable<string> frameAncestors) =>
        $"sandbox {SizerSandbox}; " +
        "default-src 'none'; " +
        $"script-src {ResizeScriptHash}; " +
        "style-src 'unsafe-inline' http: https:; " +
        "img-src http: https: data:; " +
        "font-src http: https: data:; " +
        "media-src http: https:; " +
        "frame-src 'none'; " +
        "form-action 'none'; " +
        "base-uri 'none'; " +
        "frame-ancestors " + string.Join(' ', ["'self'", .. frameAncestors.Select(SecurityHeaders.NormalizeOrigin)]);

    /// <summary>
    /// The block as a document. Its HTML goes in as written: the sandbox and the policy, not escaping, keep it away from
    /// HomePort. With scripts allowed, a small script tells the card the content's height so the frame fits it.
    /// </summary>
    public static string Document(CustomHtmlSettings settings, string? theme) =>
        Page(settings.Html, theme, settings.AllowScripts ? $"<script>{ResizeScript}</script>" : string.Empty, extraStyle: string.Empty);

    /// <summary>
    /// A hidden copy of a block whose scripts may not run, laid out at the card's width, that only reports its height,
    /// so the block's own frame (unchanged, scripts still off) can fit its content. It's laid out as the block's frame
    /// shows it: that frame has no scripting, so <c>&lt;noscript&gt;</c> content shows there, and here it becomes an
    /// ordinary element (the copy runs HomePort's script, which would hide it). Every <c>&lt;meta&gt;</c> tag becomes an
    /// empty inert element, closed straight away so nothing after it changes parent: a refresh could otherwise take the
    /// copy to a page whose scripts would run.
    /// </summary>
    public static string SizerDocument(CustomHtmlSettings settings, string? theme)
    {
        var html = NoscriptStart().Replace(settings.Html, "<hp-noscript>");
        html = NoscriptEnd().Replace(html, "</hp-noscript>");
        html = MetaTag().Replace(html, "<hp-meta></hp-meta>");
        return Page(html, theme, $"<script>{ResizeScript}</script>", extraStyle: "hp-meta{display:none}");
    }

    private static string Page(string html, string? theme, string script, string extraStyle)
    {
        var scheme = theme is "light" or "dark" ? theme : "light dark";
        var style = ":root{color-scheme:" + scheme + "}html,body{margin:0;background:transparent}" +
            "body{font:15px/1.5 Inter,system-ui,-apple-system,'Segoe UI',sans-serif;overflow-wrap:anywhere}img,video,iframe,svg{max-width:100%}" + extraStyle;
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
            {{script}}
            </head>
            <body>
            {{html}}
            </body>
            </html>
            """;
    }

    // A whole start tag, in any case: its name runs to whitespace, '/' or '>', and a '>' inside a quoted attribute value
    // doesn't end it. One left unterminated runs to the end, so no <meta start tag can survive the rewrite.
    private const string RestOfTag = "(?=[\\s/>]|$)(?:\"[^\"]*\"|'[^']*'|[^\"'>])*>?";

    [GeneratedRegex("<meta" + RestOfTag, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTag();

    [GeneratedRegex("<noscript" + RestOfTag, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoscriptStart();

    [GeneratedRegex("</noscript(?=[\\s/>]|$)[^>]*>?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoscriptEnd();

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(FramePath + "{type}", (string type, HttpContext http, HomepageWidgets widgets) =>
            ServeAsync(type, http, widgets, sizer: http.Request.Query[SizerQuery] == "1"));
        app.MapGet(FramePath + "{type}/preview", PreviewAsync).RequireGroup(GroupLevels.CoAdmin);
    }

    /// <summary>
    /// The block (or its measuring copy) for a viewer: the same gate as its card (switched on, the viewer's group, some
    /// HTML saved).
    /// </summary>
    internal static async Task<IResult> ServeAsync(string type, HttpContext http, HomepageWidgets widgets, bool sizer = false)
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

        var settings = await CustomHtmlWidget.ReadSavedAsync(context!);
        if (!sizer)
        {
            return Serve(http, settings);
        }

        Headers(http, SizerContentSecurityPolicy(FrameAncestors(http)));
        return Results.Content(SizerDocument(settings, SignInChrome.ThemeFrom(http.Request)), "text/html; charset=utf-8");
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
        Headers(http, ContentSecurityPolicy(settings.AllowScripts, FrameAncestors(http)));
        return Results.Content(Document(settings, SignInChrome.ThemeFrom(http.Request)), "text/html; charset=utf-8");
    }

    // An empty document, sandboxed like the real one, so a refusal can't be used to show anything either.
    private static IResult Refused(HttpContext http, int status)
    {
        Headers(http, ContentSecurityPolicy(allowScripts: false, FrameAncestors(http)));
        return Results.Content("<!DOCTYPE html><title>Custom HTML</title>", "text/html; charset=utf-8", statusCode: status);
    }

    private static IEnumerable<string> FrameAncestors(HttpContext http) => http.RequestServices.GetRequiredService<HomePortOptions>().FrameAncestors;

    private static void Headers(HttpContext http, string policy)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = policy;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
    }

    internal static string Version(CustomHtmlSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{settings.AllowScripts}|{settings.Html}")))[..12];
}
