using System.Net;
using HomePort.Web.Address;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using IPNetwork = System.Net.IPNetwork;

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

    private const string AddressItem = "homeport:address-settings";

    public static IApplicationBuilder UseTrustedProxyMarker(this IApplicationBuilder app, HomePortOptions options) =>
        app.Use((context, next) =>
        {
            // One set for the whole request, so a change half-way can't judge an address by two lists.
            var address = options.Address;
            context.Items[AddressItem] = address;
            // Never on HomePort's own outside ports, where anyone may connect (EdgeRequests).
            if (context.Connection.RemoteIpAddress is { } remote && !Https.EdgeRequests.Is(context) && UntrustedProxyWarning.IsTrusted(remote, address.Networks))
            {
                context.Items[Item] = true;
                if (UntrustedProxyWarning.HasForwardedHeaders(context.Request.Headers))
                {
                    options.LastProxy = remote;
                }
            }

            context.Items[PeerItem] = context.Connection.RemoteIpAddress;
            return next(context);
        });

    /// <summary>
    /// ASP.NET's forwarded headers middleware for the networks this request is judged by. It copies its options when it's
    /// made, so a change of the networks makes a new one.
    /// </summary>
    public static IApplicationBuilder UseTrustedProxies(this IApplicationBuilder app)
    {
        var loggers = app.ApplicationServices.GetRequiredService<ILoggerFactory>();
        var template = app.ApplicationServices.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        return app.Use(next =>
        {
            Tuple<AddressSnapshot, ForwardedHeadersMiddleware>? current = null;
            return context =>
            {
                var address = (AddressSnapshot)context.Items[AddressItem]!;
                var made = Volatile.Read(ref current);
                if (made is null || !ReferenceEquals(made.Item1, address))
                {
                    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = template.ForwardedHeaders, ForwardLimit = template.ForwardLimit };
                    forwarded.KnownIPNetworks.Clear();
                    forwarded.KnownProxies.Clear();
                    foreach (var network in address.Networks)
                    {
                        forwarded.KnownIPNetworks.Add(network);
                    }

                    made = Tuple.Create(address, new ForwardedHeadersMiddleware(next, loggers, Options.Create(forwarded)));
                    Volatile.Write(ref current, made);
                }

                return made.Item2.Invoke(context);
            };
        });
    }

    /// <summary>The networks this request's proxy was judged by.</summary>
    public static IReadOnlyList<IPNetwork> Networks(HttpContext context, HomePortOptions options) =>
        context.Items.TryGetValue(AddressItem, out var value) && value is AddressSnapshot address ? address.Networks : options.GetTrustedProxyNetworks();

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
