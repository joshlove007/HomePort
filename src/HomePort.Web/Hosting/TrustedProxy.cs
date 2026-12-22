using System.Net;

namespace HomePort.Web.Hosting;

/// <summary>
/// Remembers, before <c>UseForwardedHeaders</c> rewrites the client address, whether a request came straight from a
/// trusted proxy (<see cref="HomePortOptions.TrustedProxyNetworks"/>). Code that reads other proxy headers itself
/// (<c>X-Forwarded-Host</c>, <c>X-Forwarded-Uri</c>, <c>X-Original-URI</c>) asks <see cref="IsDirectPeer"/> first.
/// <c>Request.Host</c> is always the request's own <c>Host</c> header: <c>X-Forwarded-Host</c> isn't applied globally,
/// because a proxy that passes it on unchanged would let any client pick the host HomePort sees.
/// </summary>
internal static class TrustedProxy
{
    private const string Item = "homeport:from-trusted-proxy";
    private const string PeerItem = "homeport:original-peer";

    public static IApplicationBuilder UseTrustedProxyMarker(this IApplicationBuilder app, IReadOnlyList<IPNetwork> trustedNetworks) =>
        app.Use((context, next) =>
        {
            if (context.Connection.RemoteIpAddress is { } remote && UntrustedProxyWarning.IsTrusted(remote, trustedNetworks))
            {
                context.Items[Item] = true;
            }

            context.Items[PeerItem] = context.Connection.RemoteIpAddress;
            return next(context);
        });

    /// <summary>True when the request's direct peer is a trusted proxy, so its forwarding headers can be believed.</summary>
    public static bool IsDirectPeer(HttpContext context) => context.Items.TryGetValue(Item, out var value) && value is true;

    /// <summary>The address of the connection's other end, before a trusted proxy's <c>X-Forwarded-For</c> replaced it.</summary>
    public static IPAddress? OriginalPeer(HttpContext context) =>
        context.Items.TryGetValue(PeerItem, out var value) ? value as IPAddress : context.Connection.RemoteIpAddress;

    /// <summary>
    /// The host a trusted proxy named in <c>X-Forwarded-Host</c> (its last entry), or null when the peer isn't a trusted
    /// proxy or the value isn't a plain <c>host[:port]</c>. Only for forward auth, where the proxy names the protected
    /// app's host; callers still check it is one HomePort knows. Never use it for HomePort's own pages, cookies or links.
    /// </summary>
    public static string? ForwardedHost(HttpContext context)
    {
        if (!IsDirectPeer(context) || context.Request.Headers["X-Forwarded-Host"].LastOrDefault() is not { Length: > 0 } header)
        {
            return null;
        }

        var host = header[(header.LastIndexOf(',') + 1)..].Trim();
        return host.Length is > 0 and <= 255 && !host.Any(char.IsControl) &&
               Uri.TryCreate($"http://{host}/", UriKind.Absolute, out var uri) &&
               uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0 && uri.IdnHost.Length > 0
            ? host
            : null;
    }
}
