using System.Net;

namespace HomePort.Web.Hosting;

/// <summary>
/// Remembers, before <c>UseForwardedHeaders</c> rewrites them, whether a request came straight from a trusted proxy
/// (<see cref="HomePortOptions.TrustedProxyNetworks"/>) and the <c>Host</c> it was sent to. Code that reads other proxy
/// headers itself (<c>X-Forwarded-Uri</c>, <c>X-Original-URI</c>) asks <see cref="IsDirectPeer"/> first; code that needs
/// the host HomePort was called by uses <see cref="OriginalHost"/> rather than a header anyone could send.
/// </summary>
internal static class TrustedProxy
{
    private const string Item = "homeport:from-trusted-proxy";
    private const string HostItem = "homeport:original-host";
    private const string PeerItem = "homeport:original-peer";

    public static IApplicationBuilder UseTrustedProxyMarker(this IApplicationBuilder app, IReadOnlyList<IPNetwork> trustedNetworks) =>
        app.Use((context, next) =>
        {
            if (context.Connection.RemoteIpAddress is { } remote && UntrustedProxyWarning.IsTrusted(remote, trustedNetworks))
            {
                context.Items[Item] = true;
            }

            context.Items[HostItem] = context.Request.Host;
            context.Items[PeerItem] = context.Connection.RemoteIpAddress;
            return next(context);
        });

    /// <summary>True when the request's direct peer is a trusted proxy, so its forwarding headers can be believed.</summary>
    public static bool IsDirectPeer(HttpContext context) => context.Items.TryGetValue(Item, out var value) && value is true;

    /// <summary>The address of the connection's other end, before a trusted proxy's <c>X-Forwarded-For</c> replaced it.</summary>
    public static IPAddress? OriginalPeer(HttpContext context) =>
        context.Items.TryGetValue(PeerItem, out var value) ? value as IPAddress : context.Connection.RemoteIpAddress;

    /// <summary>The <c>Host</c> the request was sent to, before a trusted proxy's <c>X-Forwarded-Host</c> replaced it.</summary>
    public static HostString OriginalHost(HttpContext context) =>
        context.Items.TryGetValue(HostItem, out var value) && value is HostString host ? host : context.Request.Host;
}
