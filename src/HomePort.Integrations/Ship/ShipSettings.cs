using System.Net;

namespace HomePort.Integrations.Ship;

/// <summary>
/// The SHIP widget's settings, section <c>homepage.ship</c>. HomePort's own: Organizr has no SHIP card, so nothing
/// imports these. The metrics token is a secret, <see cref="TokenSecret"/>, never stored here; <see cref="TokenFile"/>
/// can point at a file instead (<c>file:/run/secrets/ship_metrics_token</c>), which wins when set.
/// </summary>
public sealed class ShipSettings
{
    public const string Section = "homepage.ship";

    public const string TokenSecret = "homepage.ship.metricsToken";

    /// <summary>SHIP's address as HomePort's server reaches it; the card reads <c>&lt;url&gt;/metrics</c>.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Empty, or <c>file:/absolute/path</c>: read the token from that file instead of the stored secret.</summary>
    public string TokenFile { get; set; } = string.Empty;

    /// <summary>Show a link to SHIP on the card.</summary>
    public bool ShowLink { get; set; }

    /// <summary>Where the link goes, for when browsers reach SHIP at another address than HomePort's server; empty uses <see cref="Url"/>.</summary>
    public string LinkUrl { get; set; } = string.Empty;

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>Where SHIP is; null when the URL is empty, not a usable http(s) URL, or one the token may not go to (<see cref="UrlProblem"/>).</summary>
    public IntegrationServer? Server() => UrlProblem(Url) is null ? IntegrationServer.Create(Url) : null;

    private static readonly IPNetwork[] LocalNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fc00::/7"),
    ];

    private static readonly IPNetwork[] NeverNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    private static readonly string[] LocalSuffixes = [".lan", ".local", ".localhost", ".home.arpa", ".internal", ".localdomain"];

    /// <summary>
    /// Why the metrics token can't be sent to <paramref name="url"/>, or null when it can (an empty URL is "not set up",
    /// not a problem). The address rules every widget has (an http(s) URL without a query or fragment, as
    /// <see cref="IntegrationServer"/> reads it), plus: no user name or password in it; plain http only to this computer
    /// or the local network (a private address, or a host name without a dot or under <c>.lan</c>, <c>.local</c>,
    /// <c>.home.arpa</c>, <c>.internal</c>), since the token would travel in the clear; and never a link-local (cloud
    /// metadata), multicast or unspecified address.
    /// </summary>
    public static string? UrlProblem(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!IntegrationServer.TryNormalize(url, out var uri) || uri.UserInfo.Length > 0)
        {
            return "SHIP's URL must be an http or https address without a user name, password or query.";
        }

        var address = IPAddress.TryParse(uri.DnsSafeHost, out var literal) ? Plain(literal) : null;
        if (address is not null && NeverNetworks.Any(network => network.Contains(address)))
        {
            return "HomePort doesn't send the metrics token to link-local, multicast or unspecified addresses.";
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !(address is null ? IsLocalName(uri.DnsSafeHost) : IsLocalAddress(address)))
        {
            return "Use https for SHIP. Plain http only works on your local network, since the metrics token would travel in the clear.";
        }

        return null;
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsLocalAddress(IPAddress address) =>
        IPAddress.IsLoopback(address) || LocalNetworks.Any(network => network.Contains(address));

    private static bool IsLocalName(string host) =>
        !host.Contains('.', StringComparison.Ordinal) || LocalSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
}
