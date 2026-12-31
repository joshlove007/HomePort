using Microsoft.AspNetCore.Diagnostics;

namespace HomePort.Web.Hosting;

/// <summary>
/// Interactive pages talk to HomePort over <c>/_blazor</c> (a WebSocket, or long polling without one). Browsers say
/// whose page asks in <c>Origin</c>, and everything under that path (the connection itself, negotiate, polls, disconnect)
/// has to come from HomePort's own address. Browsers leave <c>Origin</c> off a page's own <c>GET</c>s (long polling), never off a WebSocket or
/// a <c>POST</c>; <c>Sec-Fetch-Site</c> decides then. With neither it's a script, or an old browser's plain <c>GET</c>.
/// </summary>
internal static partial class PageConnectionOrigin
{
    private static int _warned;

    public static void UsePageConnectionOrigin(this WebApplication app) => app.Use((http, next) =>
    {
        if (!http.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase) ||
            IsOwn(http, http.Request.Headers.Origin.ToString(), http.Request.Headers["Sec-Fetch-Site"].ToString()))
        {
            return next(http);
        }

        // A proxy that hides the browser's host looks the same as another site: say once what to check.
        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            LogRefused(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PageConnectionOrigin)),
                http.Request.Headers.Origin.ToString() is { Length: <= 200 } origin ? origin : "another site", http.Request.Host.Value ?? string.Empty);
        }

        // A script asked, not a person: no status page (which would also turn a refused POST into a 400).
        http.Features.Get<IStatusCodePagesFeature>()?.Enabled = false;
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    });

    /// <summary>
    /// The part of the scheme that has to match: an http page on an https request doesn't. An https page on a request that
    /// looks like http is fine, because a proxy may not say that the browser used https.
    /// </summary>
    internal static bool IsHttpPageOnHttps(HttpRequest request, Uri page) => request.IsHttps && page.Scheme == Uri.UriSchemeHttp;

    private static bool IsOwn(HttpContext http, string origin, string fetchSite) =>
        origin.Length > 0 ? IsOwnAddress(http, origin) : fetchSite is "" or "same-origin" or "none";

    /// <summary>
    /// Whether <paramref name="origin"/> is the address this request came to: its <c>Host</c> with the port (so every name
    /// HomePort answers to counts, each for itself), the host a trusted proxy names, or <c>PublicUrl</c>, for a proxy that
    /// passes the host on without its port. Of the scheme only <see cref="IsHttpPageOnHttps"/> counts.
    /// <c>PublicUrl</c> is read each time, so a changed address counts at once; the old one still does until the change is
    /// confirmed or undone, so the page there can undo it.
    /// </summary>
    private static bool IsOwnAddress(HttpContext http, string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var page) || page.Scheme is not ("http" or "https") || IsHttpPageOnHttps(http.Request, page))
        {
            return false;
        }

        var address = http.RequestServices.GetRequiredService<HomePortOptions>().Address;
        return Same(http.Request.Authority()) || Same(TrustedProxy.ForwardedHost(http)) || SameAs(address.PublicUrl) || SameAs(address.PendingOrigin);

        bool SameAs(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var home) && Same(home.Authority);

        // Read with the page's scheme, so a port left out means the same default on both sides.
        bool Same(string? authority) =>
            !string.IsNullOrEmpty(authority) && Uri.TryCreate($"{page.Scheme}://{authority}/", UriKind.Absolute, out var own) &&
            own.Port == page.Port && string.Equals(own.HostName().TrimEnd('.'), page.HostName().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    [LoggerMessage(EventId = 926, Level = LogLevel.Warning, Message =
        "Refused a live page connection from {Origin}, because it came in for {Host}. If that is HomePort's own address, its admin " +
        "pages won't respond: set HomePort__PublicUrl to it, or have the proxy pass the browser's Host on with its port (nginx: " +
        "proxy_set_header Host $http_host). This is only logged once.")]
    private static partial void LogRefused(ILogger logger, string origin, string host);
}
