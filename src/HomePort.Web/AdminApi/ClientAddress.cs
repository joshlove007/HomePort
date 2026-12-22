using System.Net;
using HomePort.Web.Hosting;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The caller's address when HomePort can vouch for it, for decisions that depend on where a call comes from (the setup
/// call, a token's allowed networks). Null when it can't: forwarding headers a proxy HomePort doesn't trust left behind,
/// or a proxy that says it is one (<see cref="ProxyHeaders"/>) without a client HomePort believes. A trusted proxy's
/// forwarded client counts, and so does a direct connection's own address. A proxy that sends no proxy header at all
/// can't be told from a direct caller, which is why proxies must send X-Forwarded-For (docs/admin-api.md).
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

        // A trusted proxy that named its client: that client.
        var peer = TrustedProxy.OriginalPeer(http);
        if (TrustedProxy.IsDirectPeer(http) && !Equals(remote, peer))
        {
            return Normal(remote);
        }

        // Otherwise the connection's own end is the caller (the Docker host's gateway for a call made on the server),
        // unless it says it's a proxy after all.
        return Proxied(http.Request.Headers) ? null : Normal(remote);
    }

    // A peer carrying any of these is a proxy that didn't say (in a way HomePort believes) who its client was.
    private static readonly string[] ProxyHeaders =
        ["Forwarded", "Via", "X-Real-IP", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Original-Proto", "X-Original-Host"];

    private static bool Proxied(IHeaderDictionary headers) => ProxyHeaders.Any(headers.ContainsKey);

    private static IPAddress Normal(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
