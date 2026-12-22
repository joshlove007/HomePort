using System.Net;
using HomePort.Web.Hosting;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The caller's address when HomePort can vouch for it, for decisions that depend on where a call comes from (the setup
/// call, a token's allowed networks). Null when it can't: forwarding headers a proxy HomePort doesn't trust left behind,
/// or a trusted proxy that didn't say who its client was (its own address says nothing about the caller). A direct
/// connection, a trusted proxy's forwarded client, and a direct call over loopback all count.
/// </summary>
internal static class ClientAddress
{
    public static IPAddress? Verified(HttpContext http)
    {
        var remote = http.Connection.RemoteIpAddress;
        if (remote is null || http.Request.Headers.ContainsKey("X-Forwarded-For"))
        {
            return null;
        }

        // A peer HomePort doesn't trust as a proxy counts as the caller, unless it says it's a proxy after all.
        if (!TrustedProxy.IsDirectPeer(http))
        {
            return Proxied(http.Request.Headers) ? null : Normal(remote);
        }

        var peer = TrustedProxy.OriginalPeer(http);
        return !Equals(remote, peer) ? Normal(remote)
            : peer is not null && IPAddress.IsLoopback(peer) && !Proxied(http.Request.Headers) ? Normal(peer)
            : null;
    }

    // A peer carrying any of these is a proxy that didn't say (in a way HomePort believes) who its client was. One that
    // sends none can't be told from the server itself, which is why a proxy must send X-Forwarded-For (docs/admin-api.md).
    private static readonly string[] ProxyHeaders =
        ["Forwarded", "Via", "X-Real-IP", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Original-Proto", "X-Original-Host"];

    private static bool Proxied(IHeaderDictionary headers) => ProxyHeaders.Any(headers.ContainsKey);

    private static IPAddress Normal(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
