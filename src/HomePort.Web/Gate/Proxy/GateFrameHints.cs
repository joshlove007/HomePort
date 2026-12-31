using System.Collections.Concurrent;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Gated hosts that refused to be shown inside HomePort the last time a signed-in, allowed person opened them in a frame
/// (<c>Sec-Fetch-Dest: iframe</c>, a full HTML page whose policy leaves out HomePort's origin; guests, redirects, errors
/// and 304s never set or clear it). A browser can't tell from the portal
/// (a refused frame still fires <c>load</c>), so the portal asks <see cref="IsBlocked"/> and sets
/// <c>data-frame-hint="blocked"</c> on the pane. In memory only: a hint lasts <see cref="Lifetime"/>, until a frame load
/// that passes, or until the gate's settings change (any reload).
/// </summary>
internal sealed class GateFrameHints(GateConfig config, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<int, Hint> _hints = new();

    /// <summary>True when the gated app on <paramref name="host"/> (a host name, any port) refused HomePort's frame lately.</summary>
    public bool IsBlocked(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        IsBlockedRoute(config.Match(new HostString(host)));

    private bool IsBlockedRoute(GateRoute? route, Uri? portal = null) =>
        route is not null &&
        (portal is null || GateFramingRewrite.SameOrigin(route.PortalOrigin, GateFramingRewrite.Origin(portal))) &&
        _hints.TryGetValue(route.Id, out var hint) &&
        hint.RouteId == route.RouteId &&
        hint.Expires > time.GetUtcNow();

    /// <summary>Matches host-mode apps and, on HomePort's own host, path-mode apps. Relative tab URLs use the portal's origin.</summary>
    public bool IsBlockedUrl(string? url, Uri? portal = null)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !((Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") ||
              (portal is not null && Uri.TryCreate(portal, url, out uri))))
        {
            return false;
        }
        if (uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (string.Equals(uri.HostName(), config.PortalHost, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.HostName(), portal?.HostName(), StringComparison.OrdinalIgnoreCase))
        {
            return IsBlockedRoute(config.MatchPath(uri.AbsolutePath), portal);
        }
        return IsBlockedRoute(config.Match(new HostString(uri.HostName())), portal);
    }

    internal void Record(GateRoute route, bool refused)
    {
        if (refused)
        {
            _hints[route.Id] = new Hint(route.RouteId, time.GetUtcNow() + Lifetime);
        }
        else
        {
            _hints.TryRemove(route.Id, out _);
        }
    }

    private sealed record Hint(string RouteId, DateTimeOffset Expires);
}
