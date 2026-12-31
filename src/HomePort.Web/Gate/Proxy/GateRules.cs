using System.Net;
using HomePort.Data;
using HomePort.Web.Hosting;

namespace HomePort.Web.Gate.Proxy;

/// <summary>The built-in gate's rules: who may pass, which paths and clients count, and what an admin may configure.</summary>
internal static class GateRules
{
    public const int MaxApps = 200;
    public const int MaxNetworks = 50;
    public const int MaxPathPrefixes = 50;
    public const int MaxAllowed = 100;

    public const int DefaultActivityTimeoutSeconds = 100;
    public const int MinActivityTimeoutSeconds = 10;
    public const int MaxActivityTimeoutSeconds = 86_400;
    public const int DefaultConnectTimeoutSeconds = 5;
    public const int MinConnectTimeoutSeconds = 1;
    public const int MaxConnectTimeoutSeconds = 300;

    public static bool IsActivityTimeout(int seconds) => seconds is >= MinActivityTimeoutSeconds and <= MaxActivityTimeoutSeconds;

    public static bool IsConnectTimeout(int seconds) => seconds is >= MinConnectTimeoutSeconds and <= MaxConnectTimeoutSeconds;

    /// <summary>The highest per-app upload limit, 1 TB in MB; above that "no limit" is the honest setting.</summary>
    public const int MaxRequestBodyMegabytes = 1_048_576;

    public static bool IsBodyLimit(int megabytes) => megabytes is >= 1 and <= MaxRequestBodyMegabytes;

    /// <summary>Signed in, and at or below the group <paramref name="access"/> asks for, or on one of the app's allow lists when it counts them.</summary>
    public static bool IsAllowed(GateRoute route, ForwardAuthIdentity caller, GateAccess access) =>
        caller.UserId is { } id &&
        (GroupLevels.Allows(caller.GroupId, access.MinGroupId) ||
         (access.UseAllowLists && (route.AllowedUserIds.Contains(id) || route.AllowedGroupIds.Contains(caller.GroupId))));

    /// <summary>
    /// Whether the gate would let <paramref name="caller"/> open <paramref name="path"/> (as in the browser's address, the
    /// prefix included) from where this request comes from: the check of <see cref="GateMiddleware"/>, for HomePort's own pages.
    /// </summary>
    public static bool LetsIn(HttpContext http, GateRoute route, Auth.CurrentUser caller, PathString path)
    {
        var access = GatePathRules.Access(route, route.AppPath(path));
        var lan = IsLan(route, http, http.RequestServices.GetRequiredService<HomePortOptions>().GetTrustedProxyNetworks());
        var identity = ForwardAuthIdentity.Guest with { UserId = caller.Id, GroupId = caller.GroupId };
        return !access.Refuses(lan) && (!access.NeedsSignIn(lan) || IsAllowed(route, identity, access));
    }

    /// <summary>Whether the client is on the app's LAN networks (see <see cref="IsLan"/>).</summary>
    public static bool IsLan(GateRoute route, HttpContext http, IReadOnlyList<IPNetwork> trustedProxies) =>
        IsLan(ClientAddress(http), route.LanNetworks, trustedProxies);

    /// <summary>
    /// The client's address, or null when it is unknown: a trusted proxy connected but gave no usable
    /// <c>X-Forwarded-For</c>, so the address is still the proxy's own and says nothing about who is behind it.
    /// </summary>
    public static IPAddress? ClientAddress(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        return TrustedProxy.IsDirectPeer(http) && Equals(address, TrustedProxy.OriginalPeer(http)) ? null : address;
    }

    /// <summary>
    /// The client is on one of <paramref name="networks"/>. The address is the connection's, which <c>UseForwardedHeaders</c>
    /// only replaced with the <c>X-Forwarded-For</c> entry a trusted proxy added. A trusted proxy's own address never
    /// counts (it forwarded someone without saying who), so a LAN list that happens to contain the proxy opens nothing.
    /// </summary>
    public static bool IsLan(IPAddress? address, IReadOnlyList<IPNetwork> networks, IReadOnlyList<IPNetwork> trustedProxies)
    {
        if (address is null || networks.Count == 0)
        {
            return false;
        }

        // The trust check sees the address as it arrived (it handles both forms); only the LAN match uses the plain one.
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return !UntrustedProxyWarning.IsTrusted(address, trustedProxies) && networks.Any(network => network.Contains(plain));
    }

    /// <summary>
    /// Whether <paramref name="path"/> is under one of the protected <paramref name="prefixes"/>, by whole segments and
    /// ignoring case. A path a backend might read differently than HomePort does (an encoded slash, a backslash, an empty
    /// segment, a <c>;</c> parameter, a control character, trailing dots or spaces) counts as protected, so tricks can't reach a protected
    /// page through an open one.
    /// </summary>
    public static bool IsProtectedPath(PathString path, IReadOnlyList<string> prefixes)
    {
        var value = path.HasValue ? path.Value! : "/";
        if (value.Contains('%') || value.Contains('\\') || value.Contains("//", StringComparison.Ordinal) || value.Contains(';') || value.Any(char.IsControl))
        {
            return true;
        }

        var segments = Segments(value);
        // Also catches "." and ".." segments.
        if (segments.Any(segment => segment.EndsWith('.') || char.IsWhiteSpace(segment[^1])))
        {
            return true;
        }

        return prefixes.Any(prefix =>
        {
            var wanted = Segments(prefix);
            return wanted.Length <= segments.Length &&
                   wanted.Select((segment, i) => string.Equals(segment, segments[i], StringComparison.OrdinalIgnoreCase)).All(same => same);
        });
    }

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    // Second-level labels under which many country codes sell names (example.co.uk); a best effort without the public suffix list.
    private static readonly HashSet<string> CommonSecondLevels = new(StringComparer.Ordinal) { "co", "com", "net", "org", "gov", "edu", "ac", "or", "ne", "go" };

    /// <summary>
    /// The registrable domain ("site") of a host, best effort: the last two labels, or three under a two-letter country
    /// code with a common second level (<c>nas.example.co.uk</c> is <c>example.co.uk</c>). An IP address is its own site.
    /// </summary>
    public static string RegistrableDomain(string host)
    {
        host = GateSettings.NormalizeHostName(host);
        if (IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return host;
        }

        var labels = host.Split('.');
        var take = labels.Length >= 3 && labels[^1].Length == 2 && CommonSecondLevels.Contains(labels[^2]) ? 3 : 2;
        return labels.Length <= take ? host : string.Join('.', labels[^take..]);
    }

    /// <summary>Whether two hosts are the same site for cookies (SameSite), see <see cref="RegistrableDomain"/>.</summary>
    public static bool IsSameSite(string host, string other) => RegistrableDomain(host) == RegistrableDomain(other);

    /// <summary>
    /// Whether another site's page made this request to <paramref name="host"/>. Browsers say so in <c>Sec-Fetch-Site</c>,
    /// except Chromium on a WebSocket handshake; that always names its page in <c>Origin</c>, which must then be the app's
    /// own host or one the shared cookie (<paramref name="sharedCookieDomain"/>) reaches, with a scheme that
    /// fits. Neither header: not a browser's page.
    /// </summary>
    public static bool IsCrossSite(HttpRequest request, string host, string? sharedCookieDomain)
    {
        if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site)
        {
            return site == "cross-site";
        }

        if (request.Headers.Origin.ToString() is not { Length: > 0 } origin)
        {
            return false;
        }

        return !Uri.TryCreate(origin, UriKind.Absolute, out var page) || !page.HasValidHost() || Hosting.PageConnectionOrigin.IsHttpPageOnHttps(request, page) ||
            GateSettings.NormalizeHostName(page.HostName()).Trim('[', ']') is var name &&
            name != GateSettings.NormalizeHostName(host).Trim('[', ']') && !AppAddresses.CookieReaches(sharedCookieDomain, name);
    }

    /// <summary>A browser asking for a page, which gets a redirect or an HTML page; anything else gets a bare status.</summary>
    public static bool IsBrowserNavigation(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
        request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses CIDRs (or single addresses); also returns the first entry that isn't one, or a note about the limit. IPv4
    /// written in IPv6 form (<c>::ffff:192.168.0.0/120</c>) becomes the plain IPv4 network, which is what
    /// <see cref="IsLan"/> compares client addresses in.
    /// </summary>
    public static (List<IPNetwork> Networks, string? Invalid) ParseNetworks(IEnumerable<string> entries)
    {
        var networks = new List<IPNetwork>();
        foreach (var raw in entries.Select(entry => entry.Trim()).Where(entry => entry.Length > 0))
        {
            if (IPNetwork.TryParse(raw, out var network))
            {
                network = Plain(network);
                // Everyone isn't a LAN.
                if (network.PrefixLength == 0)
                {
                    return (networks, raw);
                }

                networks.Add(network);
            }
            else if (IPAddress.TryParse(raw, out var address))
            {
                networks.Add(Plain(new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)));
            }
            else
            {
                return (networks, raw);
            }
        }

        return networks.Count > MaxNetworks ? (networks, $"more than {MaxNetworks} networks") : (networks, null);
    }

    /// <summary>
    /// Ranges that are never anyone else's, so a LAN list may hold them at their natural size: private, Tailscale and
    /// CGNAT, loopback, link-local and unique local addresses.
    /// </summary>
    private static readonly IPNetwork[] OwnNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("::1/128"),
    ];

    /// <summary>
    /// Why <paramref name="entry"/> (a LAN network as typed) covers too much to count as home, or null when it doesn't or
    /// isn't a network at all (<see cref="ParseNetworks"/> says so). Anything inside a private range (<see cref="OwnNetworks"/>)
    /// is fine. Otherwise IPv4 shorter than /8 and IPv6 shorter than /16 cover a big part of the internet, and a public
    /// network wider than /16 (IPv6: /32) is someone else's: anyone in it would get in as if they were at home.
    /// </summary>
    /// <remarks>An IPv6 network around <c>::ffff:0:0/96</c> holds every IPv4 address too, since those arrive in that form.</remarks>
    public static string? TooWide(string entry)
    {
        var (networks, invalid) = ParseNetworks([entry]);
        if (invalid is not null || networks.Count != 1)
        {
            return null;
        }

        var network = networks[0];
        if (OwnNetworks.Any(own => own.Contains(network.BaseAddress) && network.PrefixLength >= own.PrefixLength))
        {
            return null;
        }

        var ipv4 = network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        if (network.PrefixLength < (ipv4 ? 8 : 16) || (!ipv4 && network.Contains(IPAddress.Any.MapToIPv6())))
        {
            return $"{entry.Trim()} covers a large part of the internet, not a home network. LAN lists are for your own networks, such as 192.168.1.0/24.";
        }

        return network.PrefixLength < (ipv4 ? 16 : 32)
            ? $"{entry.Trim()} is a public network wider than {(ipv4 ? "/16" : "/32")}. LAN lists are for your own networks, such as 192.168.1.0/24, or a public range of yours no wider than that."
            : null;
    }

    /// <summary>
    /// The first problem with a LAN list's entries that cover too much (<see cref="TooWide"/>), or null. An entry that is
    /// already in <paramref name="saved"/> passes: a list saved before this rule keeps working, and other changes can still
    /// be saved next to it; the gate page warns about it instead (<see cref="TooWideEntries"/>).
    /// </summary>
    public static string? TooWideError(IEnumerable<string> entries, IEnumerable<string?>? saved)
    {
        var kept = (saved ?? []).OfType<string>().Select(entry => entry.Trim()).ToHashSet(StringComparer.Ordinal);
        return entries.Where(entry => !kept.Contains(entry.Trim())).Select(TooWide).FirstOrDefault(problem => problem is not null);
    }

    /// <summary>Whether <paramref name="entries"/> let in an address that <paramref name="saved"/> didn't. Writing one differently, or narrower, adds nothing.</summary>
    public static bool AddsNetworks(IEnumerable<string> entries, IEnumerable<string?>? saved)
    {
        var before = ParseNetworks((saved ?? []).OfType<string>()).Networks;
        return ParseNetworks(entries).Networks.Any(network => !HomeNetwork.Covers(before, network));
    }

    /// <summary>The saved entries of a LAN list that cover too much (<see cref="TooWide"/>), for the gate page's warning.</summary>
    public static List<string> TooWideEntries(IEnumerable<string?>? entries) =>
        [.. (entries ?? []).OfType<string>().Where(entry => TooWide(entry) is not null).Select(entry => entry.Trim())];

    // A network inside ::ffff:0:0/96 (its base address can only be mapped when the prefix covers those 96 bits).
    private static IPNetwork Plain(IPNetwork network) =>
        network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96
            ? new IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
            : network;

    /// <summary>Splits an admin's list on commas, spaces and line breaks.</summary>
    public static List<string> SplitList(string? text) =>
        [.. (text ?? string.Empty).Split([',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>Path prefixes for <see cref="GateMode.Paths"/>: <c>/admin</c>, kept as typed but without a trailing slash.</summary>
    public static (List<string> Prefixes, string? Invalid) ParsePathPrefixes(string? text)
    {
        var prefixes = new List<string>();
        foreach (var raw in SplitList(text))
        {
            var prefix = raw.Length > 1 ? raw.TrimEnd('/') : raw;
            if (!prefix.StartsWith('/') || prefix.Length > 200 || prefix.Contains("//", StringComparison.Ordinal) ||
                prefix.IndexOfAny(['%', '\\', '?', '#', ';']) >= 0 || prefix.Any(char.IsControl) ||
                Segments(prefix).Any(segment => segment is "." or ".."))
            {
                return (prefixes, raw);
            }

            if (!prefixes.Contains(prefix, StringComparer.OrdinalIgnoreCase))
            {
                prefixes.Add(prefix);
            }
        }

        return prefixes.Count > MaxPathPrefixes ? (prefixes, $"more than {MaxPathPrefixes} prefixes") : (prefixes, null);
    }

    /// <summary>A gated host: a plain host name (no wildcard, no port), compared lower case. An international one becomes its <c>xn--</c> form.</summary>
    public static string? NormalizeAppHost(string? text)
    {
        var host = HostNames.Ascii(GateSettings.NormalizeHostName(text ?? string.Empty));
        return host.Length > 0 && !host.StartsWith('*') && !host.StartsWith('.') && GateSettings.IsValid(host) &&
               (!host.Contains("xn--", StringComparison.Ordinal) || HostNames.Readable(host) is not null) ? host : null;
    }

    /// <summary>
    /// The backend URL as saved, or an error: an absolute http(s) URL without user info, query or fragment. Loopback,
    /// link-local and unspecified addresses (and <c>localhost</c>) need <paramref name="allowLocal"/>.
    /// </summary>
    public static (Uri? Url, string? Error) CheckBackend(string? text, bool allowLocal)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment) || url.AbsoluteUri.Length > 2000 || !url.HasValidHost())
        {
            return (null, "The backend must be an http(s) URL like http://192.168.1.10:8989, without user name, query or fragment.");
        }

        if (IsLocal(url) && !allowLocal)
        {
            return (null, "That backend is a loopback or link-local address; tick \"Allow a local backend\" if that's intended.");
        }

        return (url, null);
    }

    internal static bool IsLocal(Uri url)
    {
        var host = url.HostName().Trim('[', ']').TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var address) && IsLocal(address);
    }

    internal static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
               IPNetwork.Parse("169.254.0.0/16").Contains(address);
    }
}
