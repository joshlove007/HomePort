using System.Net;

namespace HomePort.Web.Hosting;

/// <summary>
/// Remembers whether a request came straight from a trusted proxy (<see cref="HomePortOptions.TrustedProxyNetworks"/>).
/// <c>UseForwardedHeaders</c> replaces the connection's address with the client's, so this runs just before it. Code that
/// reads other proxy headers itself (<c>X-Forwarded-Uri</c>, <c>X-Original-URI</c>) asks <see cref="IsDirectPeer"/> first.
/// </summary>
internal static class TrustedProxy
{
    private const string Item = "homeport:from-trusted-proxy";

    public static IApplicationBuilder UseTrustedProxyMarker(this IApplicationBuilder app, IReadOnlyList<IPNetwork> trustedNetworks) =>
        app.Use((context, next) =>
        {
            if (context.Connection.RemoteIpAddress is { } remote && UntrustedProxyWarning.IsTrusted(remote, trustedNetworks))
            {
                context.Items[Item] = true;
            }

            return next(context);
        });

    /// <summary>True when the request's direct peer is a trusted proxy, so its forwarding headers can be believed.</summary>
    public static bool IsDirectPeer(HttpContext context) => context.Items.TryGetValue(Item, out var value) && value is true;
}
