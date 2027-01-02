using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// The LDAP / Active Directory backend and which passwords are checked (settings section <c>ldap</c>, the names
/// docs/import.md uses). The bind account's password is the secret <c>ldap.bindPassword</c>; sign-in itself binds as
/// the person signing in and needs no stored password.
/// </summary>
internal sealed class LdapSettings : ReadableWhenDamaged
{
    public const string Section = "ldap";
    public const string BindPasswordSecret = "ldap.bindPassword";

    public const string Internal = "internal";
    public const string Both = "both";
    public const string External = "external";

    /// <summary><c>authBackend</c> = <c>ldap</c>: use the directory at all.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>authType</c>: <c>internal</c> (local accounts only), <c>external</c> (the directory only) or <c>both</c> (directory first, then local).</summary>
    [Decides]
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
    /// Check the server's TLS certificate (on by default; Organizr never checks it). Turning it off only works on
    /// Windows (<see cref="LdapGateway.CanSkipCertificateCheck"/>); on Linux the check always happens. For a private CA,
    /// upload it instead (<see cref="LdapCertificateAuthority"/>).
    /// </summary>
    public bool VerifyCertificate { get; set; } = true;

    /// <summary>HomePort's own: which directory attributes fill an account's name, principal name and addresses.</summary>
    public IdentityMapping Attributes { get; set; } = new();

    /// <summary>HomePort's own: directory groups to HomePort groups (see <see cref="DirectoryGroupSettings"/>).</summary>
    public DirectoryGroupSettings Groups { get; set; } = new();

    /// <summary>The identity mapping's defaults for this kind of directory.</summary>
    [JsonIgnore]
    public IdentityDefaults AttributeDefaults => IdentityDefaults.ForDirectory(DirectoryType);

    /// <summary>How pages name this directory, for example "From Active Directory".</summary>
    [JsonIgnore]
    public string Label => DirectoryType switch
    {
        "openLdap" => "OpenLDAP",
        "freeIpa" => "FreeIPA",
        _ => "Active Directory",
    };

    /// <summary>Every text attribute the identity mapping reads, for directory lookups.</summary>
    public IReadOnlyList<string> AttributeNames() =>
        [.. Enum.GetValues<IdentityField>().SelectMany(field => Attributes.Names(field, AttributeDefaults) ?? []).Distinct(StringComparer.OrdinalIgnoreCase)];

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
    public (string[] Hosts, int Port, bool UseSsl) Endpoints() => DirectoryIdentity.Endpoints(Hosts, UseSsl);

    // Organizr keeps one comma separated string; accept that inside an entry too.
    private IEnumerable<string> HostEntries() =>
        (Hosts ?? []).SelectMany(entry => entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// Whether <paramref name="user"/>'s HomePort password may sign them in, the directory aside. While these can't be read,
    /// nobody knows whether only the directory may check passwords. So there's one way in then: the Local account, or without
    /// one the Admins with a password of their own.
    /// </summary>
    public async Task<bool> LocalPasswordWorksAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        !Damaged ? user.DirectorySignInDisabled || Mode != External
        : user.IsLocalAccount || (user.GroupId == GroupLevels.Admin &&
            (user.DirectorySignInDisabled || (user.AuthSource != DirectoryIdentity.Provider && user.PasswordFromDirectory != true)) &&
            !await db.Users.AnyAsync(u => u.IsLocalAccount, cancellationToken));

    /// <summary>
    /// The config API saves only what it was given, so without a mode nobody chose one yet. HomePort's own page always saves one,
    /// next to a field nothing else has. Organizr had none at all only while it used no directory.
    /// </summary>
    protected override bool IsWhole(JsonElement stored) =>
        (Mode is Internal or Both or External || (Mode.Length == 0 && !Enabled)) &&
        (Has(stored, nameof(Mode)) || !Has(stored, nameof(VerifyCertificate)));

    protected override void BeStrict() => (Mode, Groups) = (External, OnlyMapped());

    protected override void StayStrict(IReadOnlySet<string> read, IReadOnlySet<string> lost)
    {
        if (!read.Contains(nameof(Mode)) || (Mode is not (Internal or Both or External) && (Mode.Length > 0 || Enabled)))
        {
            Mode = External;
        }

        if (!read.Contains(nameof(Groups)))
        {
            Groups = OnlyMapped();
        }
    }

    /// <summary>The directory groups are gone as well, so nobody gets in through the directory until an Admin sets them again.</summary>
    [JsonIgnore]
    public bool GroupsLost => Damaged && Groups is { Enabled: true, DenyWhenNoMatch: true, Mappings.Count: 0 };

    private static DirectoryGroupSettings OnlyMapped() => new() { Enabled = true, DenyWhenNoMatch = true };
}
