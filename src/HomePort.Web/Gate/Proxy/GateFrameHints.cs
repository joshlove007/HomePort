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

    private readonly ConcurrentDictionary<string, Hint> _hints = new(StringComparer.Ordinal);

    /// <summary>True when the gated app on <paramref name="host"/> (a host name, any port) refused HomePort's frame lately.</summary>
    public bool IsBlocked(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        config.Match(new HostString(host)) is { } route &&
        _hints.TryGetValue(route.Host, out var hint) &&
        hint.RouteId == route.RouteId &&
        hint.Expires > time.GetUtcNow();

    /// <summary><see cref="IsBlocked"/> for the host of a tab's absolute http(s) URL; false for anything else.</summary>
    public bool IsBlockedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && IsBlocked(uri.IdnHost);

    internal void Record(GateRoute route, bool refused)
    {
        if (refused)
        {
            _hints[route.Host] = new Hint(route.RouteId, time.GetUtcNow() + Lifetime);
        }
        else
        {
            _hints.TryRemove(route.Host, out _);
        }
    }

    private sealed record Hint(string RouteId, DateTimeOffset Expires);
}
