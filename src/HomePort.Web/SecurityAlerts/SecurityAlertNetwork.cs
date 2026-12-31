using System.Net;
using HomePort.Web.Tabs;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// How alerts reach webhooks and ntfy servers: the frame check's connection rules (no loopback, link-local, multicast or
/// cloud metadata addresses, checked on the address actually dialled, so DNS can't sneak past them), and private LAN
/// addresses only for a channel whose "allow LAN" is on. No cookies, proxy or redirects; certificates checked. Tests
/// register their own handler.
/// </summary>
internal sealed record SecurityAlertNetwork(Func<bool, HttpMessageHandler> CreateHandler)
{
    /// <summary>The named clients (<see cref="IHttpClientFactory"/>) without and with LAN addresses.</summary>
    public const string Client = "security-alerts";
    public const string LanClient = "security-alerts-lan";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static SecurityAlertNetwork Default { get; } =
        new(allowLan => FrameCheck.CreateHandler(address => IsAllowed(address, allowLan), static () => { }));

    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fec0::/10"),
    ];

    /// <summary>Whether an alert may be sent to <paramref name="address"/>.</summary>
    public static bool IsAllowed(IPAddress address, bool allowLan)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return FrameCheck.IsAllowedAddress(address) && (allowLan || !PrivateNetworks.Any(network => network.Contains(address)));
    }

    /// <summary>What's wrong with <paramref name="url"/> as a place to send alerts, or null: https only, no user name or password, no fragment.</summary>
    public static string? Problem(string url, string what, bool allowLan)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.HasValidHost())
        {
            return $"The {what} must be an https:// address with a valid host name.";
        }

        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
        {
            return $"The {what} can't hold a user name, password or #fragment.";
        }

        if (uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return $"HomePort doesn't send alerts to this computer ({what}).";
        }

        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal) && !IsAllowed(literal, allowLan))
        {
            return IsAllowed(literal, allowLan: true)
                ? $"The {what} is on your local network: turn on \"Allow LAN addresses\" to send alerts there."
                : $"HomePort doesn't send alerts to loopback, link-local, multicast or cloud metadata addresses ({what}).";
        }

        return null;
    }

    /// <summary>The connection refused the address (see <see cref="FrameCheck.IsBlockedAddress"/>).</summary>
    public static bool IsBlockedAddress(Exception exception) => FrameCheck.IsBlockedAddress(exception);

    /// <summary>
    /// ntfy's publish address for <paramref name="server"/>: its path with one trailing slash (ntfy takes JSON posts at
    /// its root), the query left exactly as it is.
    /// </summary>
    public static Uri PublishUri(string server)
    {
        var builder = new UriBuilder(server.Trim());
        builder.Path = builder.Path.TrimEnd('/') + "/";
        return builder.Uri;
    }

    /// <summary>Only the host, for the delivery list and the audit log: a webhook's path can carry a token.</summary>
    public static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "an invalid address";

    /// <summary>
    /// Whether two server addresses are the same server: scheme and host without regard to case (as URLs and DNS treat
    /// them), the same port, and the path and query (which servers may read with case) exactly. A trailing slash on the
    /// path doesn't count; the query is compared as it is.
    /// </summary>
    public static bool SameServer(string? a, string? b)
    {
        a = a?.Trim() ?? string.Empty;
        b = b?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(a, UriKind.Absolute, out var first) || !Uri.TryCreate(b, UriKind.Absolute, out var second))
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }

        return string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.HostName(), second.HostName(), StringComparison.OrdinalIgnoreCase) &&
               first.Port == second.Port &&
               string.Equals(Path(first), Path(second), StringComparison.Ordinal) &&
               string.Equals(Query(first), Query(second), StringComparison.Ordinal);

        static string Path(Uri uri) => uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');

        static string Query(Uri uri) => uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
    }
}
