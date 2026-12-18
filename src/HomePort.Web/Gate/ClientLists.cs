namespace HomePort.Web.Gate;

/// <summary>
/// The allow and deny lists of <c>/api/v2/auth/{group}/{type}/{ips}</c> (docs/spec/api/auth.md): comma separated,
/// exact string match against the client address. Organizr also resolves entries not starting with a digit through DNS;
/// HomePort only does when an admin turns it on (<see cref="HostNameLookups"/>).
/// </summary>
internal static class ClientLists
{
    /// <summary>The list Organizr uses when the path names none: an address nobody has, so the list never matches.</summary>
    public const string InertList = "192.0.0.0";

    private const int MaxEntries = 50;
    private const int MaxLookups = 4;

    private static readonly HashSet<string> AllowWords = new(StringComparer.Ordinal) { "whitelist", "white", "w", "wl", "allow" };
    private static readonly HashSet<string> DenyWords = new(StringComparer.Ordinal) { "blacklist", "black", "b", "bl", "deny" };

    /// <summary>True for an allow-list type, false for a deny-list type, null for anything else.</summary>
    public static bool? IsAllowList(string type) =>
        AllowWords.Contains(type) ? true : DenyWords.Contains(type) ? false : null;

    /// <summary>The entries of every list given (path and query values), trimmed, at most <see cref="MaxEntries"/>.</summary>
    public static List<string> Combine(params IEnumerable<string?> lists) =>
        [.. lists.SelectMany(list => (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal).Take(MaxEntries)];

    /// <summary>
    /// The client's address. <c>UseForwardedHeaders</c> already took it from <c>X-Forwarded-For</c> when (and only
    /// when) the request came from a trusted proxy, using the entry that proxy added, which the browser can't fake.
    /// </summary>
    public static string ClientIp(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        if (address is null)
        {
            return "127.0.0.1";
        }

        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    /// <summary>
    /// Whether <paramref name="clientIp"/> is on the list. Host-name entries only count when <paramref name="lookups"/>
    /// is given (an admin turned on <see cref="GateSettings.ResolveListHostNames"/>); otherwise they are compared as text
    /// like every other entry, which never equals an address. A host name whose answer is unknown (lookups busy or
    /// failing, or more than a few new names in one list) counts as listed when <paramref name="unknownIsListed"/>: a
    /// deny list fails closed, an allow list doesn't let anyone in on a guess.
    /// </summary>
    public static async Task<bool> ContainsAsync(IReadOnlyList<string> entries, string clientIp, HostNameLookups? lookups, bool unknownIsListed, CancellationToken cancellationToken)
    {
        if (entries.Contains(clientIp, StringComparer.Ordinal))
        {
            return true;
        }

        if (lookups is null)
        {
            return false;
        }

        var position = 0;
        foreach (var name in entries.Where(IsHostName))
        {
            var match = await lookups.MatchAsync(name, clientIp, mayLookUp: position++ < MaxLookups, cancellationToken);
            if (match == HostNameMatch.Match || (match == HostNameMatch.Unknown && unknownIsListed))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An entry Organizr would look up in DNS: it doesn't start with a digit and looks like a host name.</summary>
    internal static bool IsHostName(string entry) =>
        entry.Length is > 0 and <= 253 &&
        !char.IsAsciiDigit(entry[0]) &&
        entry.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
}
