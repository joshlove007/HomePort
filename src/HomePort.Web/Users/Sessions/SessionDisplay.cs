using System.Net;
using System.Net.Sockets;
using HomePort.Import;

namespace HomePort.Web.Users;

/// <summary>How a session is described to people: its network rather than its address, and its browser in words.</summary>
internal static class SessionDisplay
{
    /// <summary>
    /// The network a session came from, never the full address: an IPv4 address as its /24 (<c>203.0.113.0/24</c>), an
    /// IPv6 address as its /48 (<c>2001:db8:1::/48</c>). "Unknown" when nothing usable was recorded.
    /// </summary>
    public static string Network(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return "Unknown";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var prefix = ip.AddressFamily == AddressFamily.InterNetwork ? 24 : 48;
        var bytes = ip.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        return $"{new IPAddress(bytes)}/{prefix}";
    }

    /// <summary>
    /// Where a session came from, for people rather than admins: "This computer" (loopback), "Your local network" (a
    /// private, link-local or unique local address), otherwise its <see cref="Network"/>, so "::/48" never shows up.
    /// </summary>
    public static string Place(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return "Unknown network";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Any))
        {
            return "This computer";
        }

        var bytes = ip.GetAddressBytes();
        var local = ip.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254)
            : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
        return local ? "Your local network" : Network(address);
    }

    /// <summary>What sort of device a user agent is, for its icon: <c>phone</c>, <c>tablet</c>, <c>computer</c> or <c>other</c>.</summary>
    public static string Kind(string? userAgent) =>
        string.IsNullOrWhiteSpace(userAgent) ? "other"
        : Has(userAgent, "iPad") || Has(userAgent, "Tablet") || (Has(userAgent, "Android") && !Has(userAgent, "Mobile")) ? "tablet"
        : Has(userAgent, "iPhone") || Has(userAgent, "iPod") || Has(userAgent, "Android") || Has(userAgent, "Mobile") ? "phone"
        : Has(userAgent, "Windows") || Has(userAgent, "Macintosh") || Has(userAgent, "CrOS") || Has(userAgent, "X11") || Has(userAgent, "Linux") ? "computer"
        : "other";

    /// <summary>"Firefox on Windows", "Safari on iOS", or "Unknown device" for anything unrecognised.</summary>
    public static string Device(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return "Unknown device";
        }

        var browser = Browser(userAgent);
        var os = OperatingSystem(userAgent);
        return (browser, os) switch
        {
            (null, null) => "Unknown device",
            (null, _) => $"Unknown browser on {os}",
            (_, null) => browser,
            _ => $"{browser} on {os}",
        };
    }

    /// <summary>The sign-in method in words, or null when it wasn't recorded.</summary>
    public static string? Method(string? method) => method switch
    {
        null or "" => null,
        Auth.PasswordSignIn.LocalMethod => "Password",
        Auth.LocalAccount.Method => "Local account",
        Auth.PasswordSignIn.LdapMethod => "Directory password",
        _ when method.StartsWith("oidc:", StringComparison.Ordinal) => $"Single sign-on ({method["oidc:".Length..]})",
        _ => method,
    };

    /// <summary>Sessions an Organizr import carried over have ids the importer derived from their token.</summary>
    public static bool IsImported(string sessionId) => sessionId.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal);

    // Order matters: Edge, Opera and Samsung Internet also claim to be Chrome, and Chrome claims to be Safari.
    private static string? Browser(string ua) =>
        Has(ua, "Edg/") || Has(ua, "EdgA/") || Has(ua, "EdgiOS/") ? "Edge"
        : Has(ua, "OPR/") || Has(ua, "Opera") ? "Opera"
        : Has(ua, "SamsungBrowser/") ? "Samsung Internet"
        : Has(ua, "Firefox/") || Has(ua, "FxiOS/") ? "Firefox"
        : Has(ua, "Chrome/") || Has(ua, "CriOS/") || Has(ua, "Chromium/") ? "Chrome"
        : Has(ua, "Safari/") && Has(ua, "Version/") ? "Safari"
        : Has(ua, "curl/") ? "curl"
        : null;

    // Android and iOS before Linux and macOS: their user agents mention those too.
    private static string? OperatingSystem(string ua) =>
        Has(ua, "Windows") ? "Windows"
        : Has(ua, "Android") ? "Android"
        : Has(ua, "iPhone") || Has(ua, "iPad") || Has(ua, "iPod") ? "iOS"
        : Has(ua, "CrOS") ? "ChromeOS"
        : Has(ua, "Macintosh") || Has(ua, "Mac OS X") ? "macOS"
        : Has(ua, "Linux") ? "Linux"
        : null;

    private static bool Has(string text, string value) => text.Contains(value, StringComparison.Ordinal);
}
