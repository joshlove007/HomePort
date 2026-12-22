using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;

namespace HomePort.Import;

// Report notes for an admin switching over: what behaves differently in HomePort than it did in Organizr.
public sealed partial class OrganizrImport
{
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

    /// <summary>Whether <c>verifyCertificate = false</c> really skips the directory's certificate check on this platform.</summary>
    internal static bool CertificateCheckCanBeSkipped => OperatingSystem.IsWindows();

    /// <summary>
    /// The directory's TLS as it will run: <paramref name="ldap"/> is the section after the merge, with any TLS options or
    /// servers the import kept for a stored bind password (<see cref="KeepCredentialAddresses"/>), not Organizr's alone.
    /// A plain bind gets the "without TLS" warning. LDAPS and StartTLS: Organizr never checked the directory's
    /// certificate, HomePort does (unless its own <c>verifyCertificate</c> is saved as off where that's possible), so a
    /// private CA has to be uploaded and an IP address as server name fails the name check.
    /// </summary>
    private static void WarnAboutLdapTls(Run run, JsonObject ldap)
    {
        if (SettingsMap.Scalar(ldap["enabled"]) is not true)
        {
            return;
        }

        // As the directory client reads it: LDAPS from the flag or the first usable host's scheme only, or StartTLS.
        var entries = ldap["hosts"] is JsonArray list ? list.Select(h => SettingsMap.Scalar(h) as string ?? string.Empty).ToList() : [];
        var (hosts, _, useSsl) = DirectoryIdentity.Endpoints(entries, SettingsMap.Scalar(ldap["useSsl"]) is true);
        if (!useSsl && SettingsMap.Scalar(ldap["useStartTls"]) is not true)
        {
            if (entries.Any(h => !h.StartsWith("ldaps://", StringComparison.OrdinalIgnoreCase)))
            {
                run.Report.Warn("ldap: passwords go to the directory without TLS. Use ldaps:// or StartTLS.");
            }

            return;
        }

        // Only Windows can turn the certificate check off (the directory client's CanSkipCertificateCheck); OpenLDAP on
        // Linux, the container, checks it whatever verifyCertificate says. The dry run normally runs where HomePort will.
        if (SettingsMap.Scalar(ldap["verifyCertificate"]) is false && CertificateCheckCanBeSkipped)
        {
            return;
        }

        run.Report.Warn("ldap: the directory is reached over LDAPS or StartTLS. HomePort checks its certificate (Organizr didn't): it must chain to a " +
            "trusted CA and name the server. If it comes from your own CA (usual for Active Directory), upload that CA under Admin > Sign-in " +
            "(/admin/signin, LDAP card, Upload CA certificate) or install it with the admin command (admin set-ldap-ca) before you switch, " +
            "or signing in through the directory stops working.");
        foreach (var host in hosts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(host.Trim('[', ']'), out _))
            {
                run.Report.Warn($"ldap: server {host} is an IP address. HomePort checks that the directory's certificate names the server, so " +
                    "this fails unless the certificate lists that IP address; use the name in the certificate instead (for example ldaps://dc1.corp.example.com).");
            }
        }
    }

    /// <summary>
    /// Imported addresses HomePort's server calls (<see cref="ServerAddresses"/>) on localhost, 127.0.0.0/8 or ::1: in
    /// Organizr's container that was Organizr's host or a sidecar; in HomePort's it's HomePort itself. Only values the
    /// import actually set (not saved ones it kept).
    /// </summary>
    private void WarnAboutLoopbackAddresses(Run run, string section, JsonObject imported, JsonObject merged)
    {
        var warned = new HashSet<(string, string)>();
        foreach (var target in serverAddresses(section, merged))
        {
            if (!imported.TryGetPropertyValue(target.Property, out var value) || !JsonNode.DeepEquals(value, merged[target.Property]))
            {
                continue;
            }

            var key = section == MailSection
                ? MailerPrefix + "smtpHost"
                : Array.Find(SettingsMap.Settings, rule => rule.Section == section && rule.Property == target.Property)?.Key ?? target.Property;
            WarnAboutLoopback(run, $"{section}: {key}", target.Address, warned,
                "use the app's address on your network. If a key or password is stored for it, enter it again after changing the address " +
                "(HomePort doesn't send a stored credential to a new address).");
        }
    }

    /// <summary>
    /// The loopback check for a secret that holds addresses (the iCal feeds), right after the import stored it. Only the
    /// host is ever printed: the rest of such an address can carry a private key.
    /// </summary>
    private void WarnAboutLoopbackSecret(Run run, SecretRule rule, string value)
    {
        var warned = new HashSet<(string, string)>();
        foreach (var address in secretAddresses(rule.Name, value))
        {
            WarnAboutLoopback(run, $"{rule.Name}: {rule.Key}", address, warned,
                "use the feed's address on your network, on the calendar's settings page.");
        }
    }

    // Each address is one URL (or host) as the client calls it: lists were split where they're read (ServerAddresses).
    private static void WarnAboutLoopback(Run run, string what, string address, HashSet<(string, string)> warned, string advice)
    {
        if (HostOf(address) is { } host && IsLoopback(host) && warned.Add((what, host.ToLowerInvariant())))
        {
            run.Report.Warn($"{what} points at {host}. Inside a container this points at HomePort itself, not the app; {advice}");
        }
    }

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
