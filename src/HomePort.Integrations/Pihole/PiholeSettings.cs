namespace HomePort.Integrations.Pihole;

/// <summary>
/// The Pi-hole widget's settings, section <c>homepage.pihole</c> (names and defaults are the importer's contract in
/// docs/import.md). <see cref="Url"/> may list several Pi-holes, comma separated, as Organizr's <c>piholeURL</c> does.
/// The password is a secret, <see cref="TokenSecret"/>, never stored here.
/// </summary>
public sealed class PiholeSettings
{
    public const string Section = "homepage.pihole";

    public const string TokenSecret = "homepage.pihole.token";

    /// <summary>The most Pi-holes one card asks.</summary>
    public const int MaxServers = 4;

    /// <summary>One Pi-hole's base URL, or several separated by commas.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Several Pi-holes are shown as one set of totals instead of one block each.</summary>
    public bool Combine { get; set; }

    /// <summary>Show the card's title.</summary>
    public bool HeaderToggle { get; set; } = true;

    /// <summary>HomePort only: list the most blocked domains under the counters.</summary>
    public bool ShowTopBlocked { get; set; } = true;

    /// <summary>HomePort only (Organizr has no such key for Pi-hole).</summary>
    public bool DisableCertCheck { get; set; }

    /// <summary>HomePort only (Organizr has no such key for Pi-hole).</summary>
    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 10_000;

    /// <summary>The non-empty entries of a comma-separated URL list, trimmed.</summary>
    public static IReadOnlyList<string> Entries(string? url) =>
        (url ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Every configured Pi-hole and how to reach it; null when the list is empty, longer than <see cref="MaxServers"/> or
    /// any entry isn't a usable http(s) URL. Requests get the shared fixed timeout.
    /// </summary>
    public IReadOnlyList<IntegrationServer>? Servers()
    {
        var entries = Entries(Url);
        if (entries.Count is 0 or > MaxServers)
        {
            return null;
        }

        var servers = entries.Select(entry => IntegrationServer.Create(entry, DisableCertCheck, UseCustomCertificate)).OfType<IntegrationServer>().ToList();
        return servers.Count == entries.Count ? servers : null;
    }

    /// <summary>
    /// The password for each of <paramref name="servers"/> Pi-holes: the whole stored value for one, else the stored
    /// value split at commas in the same order as the URLs (Organizr's format). Missing or empty ones are null, which
    /// means "no password": Pi-holes without one need no sign-in.
    /// </summary>
    public static IReadOnlyList<string?> Passwords(string? stored, int servers)
    {
        if (servers <= 1)
        {
            return [string.IsNullOrEmpty(stored) ? null : stored];
        }

        var parts = (stored ?? string.Empty).Split(',');
        return [.. Enumerable.Range(0, servers).Select(i => i < parts.Length && parts[i].Length > 0 ? parts[i] : null)];
    }
}
