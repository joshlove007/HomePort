using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Gate;

/// <summary>
/// Settings section <c>gate</c>: the hosts HomePort protects through forward auth. The sign-in page may send people
/// back to these hosts (<c>?rd=</c>), and <c>/auth/check</c> only builds return URLs for them.
/// </summary>
internal sealed class GateSettings
{
    public const string Section = "gate";

    public const int MaxHosts = 100;

    /// <summary>Host names (<c>sonarr.example.com</c>) or wildcards (<c>*.example.com</c>, <c>.example.com</c>).</summary>
    public List<string> Hosts { get; set; } = [];

    public const int MaxResolvableHostNames = 50;

    /// <summary>
    /// The host names that <c>/api/v2/auth</c> allow and deny lists may look up in DNS, as Organizr does for every name.
    /// The lists are part of the request, so only names an admin put here are ever looked up; any other name matches
    /// nobody.
    /// </summary>
    public List<string> ResolvableHostNames { get; set; } = [];

    /// <summary>
    /// <c>gate.proxyEnabled</c>: the built-in gate proxies the hosts on Admin > Gate (Gate/Proxy). Off by default; needs
    /// <c>HomePort__PublicUrl</c>, so sign-in links never point at a proxied host.
    /// </summary>
    public bool ProxyEnabled { get; set; }

    public const int MaxLanNetworks = 50;

    /// <summary><c>gate.lanNetworks</c>: CIDRs the built-in gate's <c>lan</c> mode lets in without sign-in, unless an app lists its own.</summary>
    public List<string> LanNetworks { get; set; } = [];

    /// <summary>
    /// <c>gate.appDomain</c>: tabs that open "this window, with a HomePort bar" get <c>&lt;slug&gt;.&lt;app domain&gt;</c>
    /// when a wildcard for it reaches HomePort (<see cref="Proxy.WildcardProbe"/>). Empty means HomePort's own host.
    /// </summary>
    public string? AppDomain { get; set; }

    /// <summary><c>gate.barStyle</c>: the bar style apps made for tabs start with.</summary>
    public Data.GateBarStyle BarStyle { get; set; }

    /// <summary>
    /// <c>gate.appPort</c>: the port people reach the gated apps on, when HomePort's public address names one. Null while nobody
    /// chose: installs from before this setting, whose apps stay on the standard port (<see cref="AppsAt"/>). One without
    /// gated apps gets <see cref="GateAppPort.HomePort"/> at its first start (<see cref="Proxy.GateConfig"/>).
    /// </summary>
    public GateAppPort? AppPort { get; set; }

    /// <summary>
    /// HomePort's address <paramref name="portal"/> with the port its apps have: where every address of an app with a host of its
    /// own starts from. The port comes from the saved address and <see cref="AppPort"/> only, never from a request.
    /// </summary>
    public Uri AppsAt(Uri portal) => AppsAt(portal, AppPort);

    internal static Uri AppsAt(Uri portal, GateAppPort? port) =>
        portal.IsDefaultPort || port == GateAppPort.HomePort ? portal : new UriBuilder(portal) { Port = -1 }.Uri;

    /// <summary>The name of a port choice in the API and the import: <c>homeport</c> or <c>standard</c>.</summary>
    public static string? PortName(GateAppPort? port) => port switch
    {
        GateAppPort.HomePort => "homeport",
        GateAppPort.Standard => "standard",
        _ => null,
    };

    /// <summary>Reads <see cref="PortName"/>; null for anything else.</summary>
    public static GateAppPort? ParsePort(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "homeport" => GateAppPort.HomePort,
        "standard" => GateAppPort.Standard,
        _ => null,
    };

    /// <summary>The last wildcard test (<see cref="Proxy.WildcardProbe"/>), or null before the first.</summary>
    public WildcardCheck? Wildcard { get; set; }

    /// <summary>Properties a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>
    /// Cleans an admin's list (comma, space or line separated): lower case, duplicates dropped. Also returns the first
    /// entry that isn't a host name (or, with <paramref name="wildcards"/>, a wildcard under a domain of at least two
    /// labels), or a note that there are more than <paramref name="max"/>, or null when all is fine.
    /// </summary>
    public static (List<string> Hosts, string? Invalid) Parse(string? text, bool wildcards, int max)
    {
        var hosts = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split([',', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = NormalizeHostName(raw);
            // Without wildcards it's a name for list lookups, which (like Organizr) only looks up entries not starting with a digit.
            if (host.Length == 0 || (wildcards ? !IsValid(host) : host.StartsWith('*') || host.StartsWith('.') || char.IsAsciiDigit(host[0]) || !IsValid(host)))
            {
                return (hosts, raw);
            }

            if (!hosts.Contains(host))
            {
                hosts.Add(host);
            }
        }

        return hosts.Count > max ? (hosts, $"more than {max} names") : (hosts, null);
    }

    /// <summary>The form host names are compared in: lower case, without a trailing dot (<c>NAS.example.com.</c> is <c>nas.example.com</c>).</summary>
    public static string NormalizeHostName(string name) => name.Trim().ToLowerInvariant().TrimEnd('.');

    internal static bool IsValid(string host)
    {
        var name = host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host.StartsWith('.') ? host[1..] : host;
        var wildcard = name.Length != host.Length;
        var labels = name.Split('.');
        return name.Length is > 0 and <= 253 &&
               (!wildcard || labels.Length >= 2) &&
               labels.All(label => label.Length is > 0 and <= 63 &&
                                   label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
                                   !label.StartsWith('-') && !label.EndsWith('-'));
    }
}

/// <summary>
/// What the last wildcard test found for <see cref="Domain"/>: whether <c>&lt;random&gt;.&lt;domain&gt;</c> reached this
/// HomePort over its scheme (DNS, certificate and reverse proxy all working), when, and in words.
/// </summary>
/// <param name="Port">The port it was asked on; null in tests from before it was noted, which asked on HomePort's own.</param>
public sealed record WildcardCheck(string Domain, bool Works, DateTime CheckedUtc, string Detail, int? Port = null)
{
    /// <summary>Whether it says something about apps of <paramref name="domain"/> at <paramref name="apps"/> (<see cref="GateSettings.AppsAt(Uri)"/>).</summary>
    internal bool IsFor(string? domain, Uri? apps, Uri? portal) => Domain == domain && (Port ?? portal?.Port) == apps?.Port;
}

/// <summary>Which port the gated apps are reached on, for a HomePort whose public address names one.</summary>
public enum GateAppPort
{
    /// <summary>The port in HomePort's public address.</summary>
    HomePort = 0,

    /// <summary>443 (80 over http), behind another proxy.</summary>
    Standard = 1,
}

/// <summary>
/// The forward-auth redirect ("Traefik mode") settings in section <c>compat</c>, names as docs/import.md uses. Other
/// properties of the section (the install <c>uuid</c>) are kept when this is saved.
/// </summary>
internal sealed class ForwardAuthRedirectSettings
{
    public const string Section = "compat";

    /// <summary><c>traefikAuthEnable</c>: denials of <c>/api/v2/auth</c> carry a <c>Location</c> to the portal.</summary>
    public bool ForwardAuthRedirect { get; set; }

    /// <summary><c>traefikDomainOverride</c>: the portal URL used in that <c>Location</c>; HomePort's own when empty.</summary>
    public string? ForwardAuthRedirectUrl { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }
}
