namespace HomePort.Web.Gate;

/// <summary>
/// The allow and deny lists of <c>/api/v2/auth/{group}/{type}/{ips}</c> (docs/spec/api/auth.md): comma separated,
/// exact string match against the client address. Organizr also resolves every entry not starting with a digit through
/// DNS; HomePort only resolves the names an admin listed (<see cref="GateSettings.ResolvableHostNames"/>).
/// </summary>
internal static class ClientLists
{
    /// <summary>The list Organizr uses when the path names none: an address nobody has, so the list never matches.</summary>
    public const string InertList = "192.0.0.0";

    /// <summary>How long one list may spend on DNS altogether; names still unanswered then are unknown.</summary>
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(3);

    private static readonly HashSet<string> AllowWords = new(StringComparer.Ordinal) { "whitelist", "white", "w", "wl", "allow" };
    private static readonly HashSet<string> DenyWords = new(StringComparer.Ordinal) { "blacklist", "black", "b", "bl", "deny" };

    /// <summary>True for an allow-list type, false for a deny-list type, null for anything else.</summary>
    public static bool? IsAllowList(string type) =>
        AllowWords.Contains(type) ? true : DenyWords.Contains(type) ? false : null;

    /// <summary>
    /// The entries of every list given (path and query values), trimmed. All of them count: comparing addresses is cheap,
    /// the request line's size limit bounds how many there are, and a deny list must never lose an entry.
    /// </summary>
    public static List<string> Combine(params IEnumerable<string?> lists) =>
        [.. lists.SelectMany(list => (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The client's address. <c>UseForwardedHeaders</c> already took it from <c>X-Forwarded-For</c> when (and only
    /// when) the request came from a trusted proxy, using the entry that proxy added, which the browser can't fake.
    /// </summary>
    public static string ClientIp(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        if (address is null)
        {
            // On HomePort's own https that's a visitor who can't be told apart, not this machine.
            return Https.EdgeRequests.Is(http) ? "unknown" : "127.0.0.1";
        }

        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    /// <summary>
    /// Whether <paramref name="clientIp"/> is on the list. Entries are compared as text; host names an admin listed in
    /// <paramref name="resolvable"/> (<see cref="GateSettings.ResolvableHostNames"/>) are also looked up. Any other host
    /// name is never looked up and never equals an address. A listed name with no usable answer (the lookup timed out or
    /// failed, or didn't answer within the list's time budget) counts as on the list when
    /// <paramref name="unknownIsListed"/>: a deny list fails closed, an allow list doesn't let anyone in on a guess.
    /// </summary>
    public static async Task<bool> ContainsAsync(
        IReadOnlyList<string> entries, string clientIp, IReadOnlySet<string> resolvable, HostNameLookups lookups, bool unknownIsListed, CancellationToken cancellationToken)
    {
        if (entries.Contains(clientIp, StringComparer.Ordinal))
        {
            return true;
        }

        // Compared the way the admin's list was saved, so NAS.example.com. is the listed nas.example.com.
        var names = entries.Select(GateSettings.NormalizeHostName).Where(resolvable.Contains).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return false;
        }

        // At most the admin's 50 names, all at once, within one time budget.
        using var budget = new CancellationTokenSource(LookupBudget, lookups.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var matches = await Task.WhenAll(names.Select(async name =>
        {
            try
            {
                return await lookups.MatchAsync(name, clientIp, linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return HostNameMatch.Unknown;
            }
        }));

        if (matches.Contains(HostNameMatch.Match))
        {
            return true;
        }

        return unknownIsListed && matches.Contains(HostNameMatch.Unknown);
    }

    /// <summary>
    /// An entry Organizr would look up in DNS: it doesn't start with a digit and looks like a host name. Judged in the
    /// form names are compared in (<see cref="GateSettings.NormalizeHostName"/>), so a 253-character name with its
    /// trailing dot still counts.
    /// </summary>
    internal static bool IsHostName(string entry) =>
        GateSettings.NormalizeHostName(entry) is { Length: > 0 and <= 253 } name &&
        !char.IsAsciiDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
}
