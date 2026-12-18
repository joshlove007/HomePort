using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Auth;

/// <summary>
/// The LDAP / Active Directory backend and which passwords are checked (settings section <c>ldap</c>, the names
/// docs/import.md uses). The bind account's password is the secret <c>ldap.bindPassword</c>; sign-in itself binds as
/// the person signing in and needs no stored password.
/// </summary>
internal sealed class LdapSettings
{
    public const string Section = "ldap";
    public const string BindPasswordSecret = "ldap.bindPassword";

    public const string Internal = "internal";
    public const string Both = "both";
    public const string External = "external";

    /// <summary><c>authBackend</c> = <c>ldap</c>: use the directory at all.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>authType</c>: <c>internal</c> (local accounts only), <c>external</c> (the directory only) or <c>both</c> (directory first, then local).</summary>
    public string Mode { get; set; } = Internal;

    /// <summary><c>authBackendHost</c>: <c>ldap://host[:port]</c> or <c>ldaps://host[:port]</c> entries.</summary>
    public List<string> Hosts { get; set; } = [];

    /// <summary><c>authBackendHostPrefix</c>, for example <c>EXAMPLE\</c> or <c>uid=</c>.</summary>
    public string UserPrefix { get; set; } = string.Empty;

    /// <summary><c>authBackendHostSuffix</c>, for example <c>@example.com</c> or <c>,ou=people,dc=example,dc=com</c>.</summary>
    public string UserSuffix { get; set; } = string.Empty;

    /// <summary><c>ldapBindUsername</c>: optional account for lookups without a signed-in person (avatars, the connection test).</summary>
    public string BindUsername { get; set; } = string.Empty;

    /// <summary><c>ldapSSL</c>: LDAPS.</summary>
    public bool UseSsl { get; set; }

    /// <summary><c>ldapTLS</c>: StartTLS on a plain connection.</summary>
    public bool UseStartTls { get; set; }

    /// <summary><c>authBaseDN</c>: where to look people up.</summary>
    public string BaseDn { get; set; } = string.Empty;

    /// <summary><c>ldapType</c>: <c>activeDirectory</c>, <c>openLdap</c> or <c>freeIpa</c>.</summary>
    public string DirectoryType { get; set; } = "activeDirectory";

    /// <summary>
    /// Check the server's TLS certificate (on by default; Organizr never checks it). On Linux the container's trusted
    /// CAs apply; add yours there, or turn this off for a self-signed directory you trust (Windows only).
    /// </summary>
    public bool VerifyCertificate { get; set; } = true;

    /// <summary>Properties other code (or a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    public bool IsConfigured => HostEntries().Any();

    /// <summary>Directory passwords are checked: the backend is on and the mode isn't <c>internal</c>.</summary>
    public bool UsedForSignIn => Enabled && IsConfigured && Mode is Both or External;

    /// <summary>
    /// The host names, the port and whether to use LDAPS. Only the first host's port counts and an <c>ldaps://</c>
    /// scheme on the first host turns LDAPS on (docs/spec/auth-and-sso.md §2.2).
    /// </summary>
    public (string[] Hosts, int Port, bool UseSsl) Endpoints()
    {
        var hosts = new List<string>();
        int? port = null;
        var useSsl = UseSsl;
        foreach (var entry in HostEntries())
        {
            var text = entry.Contains("://", StringComparison.Ordinal) ? entry : "ldap://" + entry;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                continue;
            }

            var secure = uri.Scheme.Equals("ldaps", StringComparison.OrdinalIgnoreCase);
            if (hosts.Count == 0)
            {
                useSsl |= secure;
                port = uri.IsDefaultPort || uri.Port <= 0 ? (useSsl ? 636 : 389) : uri.Port;
            }

            hosts.Add(uri.Host);
        }

        return ([.. hosts], port ?? (useSsl ? 636 : 389), useSsl);
    }

    // Organizr keeps one comma separated string; accept that inside an entry too.
    private IEnumerable<string> HostEntries() =>
        Hosts.SelectMany(entry => entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
