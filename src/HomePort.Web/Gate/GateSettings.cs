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

    /// <summary>
    /// Look up host-name entries of <c>/api/v2/auth</c> allow and deny lists in DNS, as Organizr does. Off by default:
    /// the lists are part of the request, so anyone could make HomePort look up names of their choosing.
    /// </summary>
    public bool ResolveListHostNames { get; set; }

    /// <summary>Properties other code (the built-in gate, a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>
    /// Cleans an admin's list (comma, space or line separated): lower case, duplicates dropped. Also returns the first
    /// entry that isn't a host name or a wildcard under a domain of at least two labels, or null when all are fine.
    /// </summary>
    public static (List<string> Hosts, string? Invalid) Parse(string? text)
    {
        var hosts = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split([',', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var host = raw.ToLowerInvariant().TrimEnd('.');
            if (!IsValid(host))
            {
                return (hosts, raw);
            }

            if (!hosts.Contains(host))
            {
                hosts.Add(host);
            }
        }

        return hosts.Count > MaxHosts ? (hosts, $"more than {MaxHosts} hosts") : (hosts, null);
    }

    private static bool IsValid(string host)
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
