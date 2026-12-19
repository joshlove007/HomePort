using System.Net;
using System.Text.Json.Nodes;

namespace HomePort.Import;

// Report notes for an admin switching over: what behaves differently in HomePort than it did in Organizr.
public sealed partial class OrganizrImport
{
    /// <summary>Settings properties holding addresses HomePort's server connects to (not links a browser follows).</summary>
    private static readonly HashSet<string> ServerAddressProperties = new(StringComparer.Ordinal)
    {
        "url", "urlOverride", "internalUrl", "discoveryUrl", "pingUrl", "hosts",
    };

    /// <summary>Organizr settings HomePort ignores (<see cref="SettingsMap.Ignored"/>) that were on: behaviour that stops at the switch.</summary>
    private static void ReportIgnoredSettings(Run run)
    {
        foreach (var setting in SettingsMap.Ignored)
        {
            var on = setting.Keys.Where(key => IsOn(setting.Kind, run.Config.Values.GetValueOrDefault(key))).ToList();
            if (on.Count > 0)
            {
                run.Report.Warn($"Organizr had this on, and HomePort doesn't do it: {setting.What} ({string.Join(", ", on)}). It's kept in the unmapped settings only.");
            }
        }
    }

    private static bool IsOn(ValueKind kind, object? value) => kind == ValueKind.Flag
        ? Loose.Bool(value) == true
        : value is OrderedDictionary<string, object?> nested ? nested.Count > 0 : !string.IsNullOrWhiteSpace(Loose.Text(value));

    /// <summary>
    /// LDAPS and StartTLS: Organizr never checked the directory's certificate, HomePort does, so a private CA has to be
    /// uploaded and an IP address as server name fails the name check.
    /// </summary>
    private static void WarnAboutLdapTls(Run run, JsonObject ldap)
    {
        var hosts = ldap["hosts"]!.AsArray().Select(h => h!.GetValue<string>()).ToList();
        var tls = ldap["useSsl"]!.GetValue<bool>() || ldap["useStartTls"]!.GetValue<bool>() ||
            hosts.Any(h => h.TrimStart().StartsWith("ldaps://", StringComparison.OrdinalIgnoreCase));
        if (!ldap["enabled"]!.GetValue<bool>() || !tls)
        {
            return;
        }

        run.Report.Warn("ldap: the directory is reached over LDAPS or StartTLS. HomePort checks its certificate (Organizr didn't): it must chain to a " +
            "trusted CA and name the server. If it comes from your own CA (usual for Active Directory), upload that CA under Admin > Sign-in " +
            "(/admin/signin, LDAP card, Upload CA certificate) before you switch, or signing in through the directory stops working.");
        foreach (var host in hosts.Select(HostOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(host.Trim('[', ']'), out _))
            {
                run.Report.Warn($"ldap: server {host} is an IP address. HomePort checks that the directory's certificate names the server, so " +
                    "this fails unless the certificate lists that IP address; use the name in the certificate instead (for example ldaps://dc1.corp.example.com).");
            }
        }
    }

    /// <summary>
    /// Imported server-side addresses on localhost, 127.0.0.0/8 or ::1: in Organizr's container that was Organizr's
    /// host or a sidecar; in HomePort's it's HomePort itself. Only values the import actually set (not ones it kept).
    /// </summary>
    private static void WarnAboutLoopbackAddresses(Run run, string section, JsonObject imported, JsonObject merged)
    {
        foreach (var (property, value) in imported)
        {
            if (!ServerAddressProperties.Contains(property) || !JsonNode.DeepEquals(value, merged[property]))
            {
                continue;
            }

            var key = Array.Find(SettingsMap.Settings, rule => rule.Section == section && rule.Property == property)?.Key ?? property;
            foreach (var host in Addresses(value).Select(HostOf).OfType<string>().Where(IsLoopback).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                run.Report.Warn($"{section}: {key} points at {host}. Inside a container this points at HomePort itself, not the app; use the " +
                    "app's address on your network. If a key or password is stored for it, enter it again after changing the address " +
                    "(HomePort doesn't send a stored credential to a new address).");
            }
        }
    }

    private static IEnumerable<string> Addresses(JsonNode? value) => value switch
    {
        JsonArray items => items.Select(item => item?.GetValue<string>() ?? string.Empty),
        JsonValue text when text.TryGetValue<string>(out var list) => list.Split(','),
        _ => [],
    };

    /// <summary>The host of an address such as <c>http://host:port/path</c>, <c>ldaps://host</c> or a bare <c>host:port</c>; null when there's none.</summary>
    internal static string? HostOf(string address)
    {
        var text = address.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        // A bare IPv6 address (::1) isn't a URL without its brackets.
        if (!text.Contains("://", StringComparison.Ordinal) && text.Count(c => c == ':') >= 2 && IPAddress.TryParse(text, out var bare))
        {
            return $"[{bare}]";
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : null;
    }

    internal static bool IsLoopback(string host)
    {
        // A fully qualified name keeps its trailing dot ("localhost.") in Uri.Host.
        host = host.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) &&
            IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }
}
