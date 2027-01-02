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
    /// next to a field nothing else has. While the directory is off, a mode HomePort doesn't know only means that it checks its own
    /// passwords: older versions, the import and the config API saved whatever Organizr had.
    /// </summary>
    protected override bool IsWhole(JsonElement stored) =>
        (KnowsMode || !Enabled) && (Has(stored, nameof(Mode)) || !Has(stored, nameof(VerifyCertificate)));

    private bool KnowsMode => Mode is Internal or Both or External;

    /// <summary>The mode, for saving it again: one HomePort doesn't know checked its own passwords.</summary>
    [JsonIgnore]
    public string ModeInUse => KnowsMode ? Mode : Internal;

    protected override void BeStrict() => (Mode, UseSsl, Groups, GroupsLost, LdapsTurnedOn) = (External, true, OnlyMapped(), true, true);

    protected override void StayStrict(IReadOnlySet<string> missing)
    {
        if (!KnowsMode && (Enabled || missing.Contains(nameof(Enabled))))
        {
            NotKnown(nameof(Mode));
            Mode = External;
        }
        else if (missing.Contains(nameof(Mode)) && !missing.Contains(nameof(VerifyCertificate)))
        {
            NotKnown(nameof(Mode));
        }

        // What isn't stored was off. What can't be read may have been on.
        _tlsBefore = new LdapSettings
        {
            Hosts = Hosts,
            UseSsl = IsLost(nameof(UseSsl)) || (UseSsl && !missing.Contains(nameof(UseSsl))),
            UseStartTls = UseStartTls || IsLost(nameof(UseStartTls)),
            VerifyCertificate = VerifyCertificate,
        };
        // Passwords never go to the directory unencrypted because nobody knows how they went before.
        var ssl = UseSsl && !missing.Contains(nameof(UseSsl));
        UseSsl = missing.Contains(nameof(UseSsl)) ? !UseStartTls : UseSsl || missing.Contains(nameof(UseStartTls));
        LdapsTurnedOn = UseSsl && !ssl;

        // A section from before there were directory groups never had any.
        if (missing.Contains(nameof(Groups)) && !IsLost(nameof(Groups)))
        {
            Groups = new();
            return;
        }

        const string Part = nameof(Groups) + ".";
        // Without one of these three it refuses more people than it was set to as well.
        GroupsLost = IsLost(nameof(Groups)) || missing.Contains(Part + nameof(DirectoryGroupSettings.Enabled)) ||
            missing.Contains(Part + nameof(DirectoryGroupSettings.Mappings)) || missing.Contains(Part + nameof(DirectoryGroupSettings.DenyWhenNoMatch));
        if (GroupsLost)
        {
            // Nobody can tell any more whom a mapping kept out of the default group, or named.
            Groups.DenyWhenNoMatch = true;
            Groups.DefaultGroupId = Admin.SettingsRepair.WithoutAdmins(Groups.DefaultGroupId);
        }

        Groups.Unreadable = GroupsLost || (Groups.Unreadable && !missing.Contains(Part + nameof(DirectoryGroupSettings.Unreadable)));
    }

    private LdapSettings? _tlsBefore;

    /// <summary>How passwords went to the directory before a repair, as far as that's stored: for telling whether a save makes it less safe.</summary>
    internal LdapSettings TlsBefore() => _tlsBefore ?? this;

    /// <summary>LDAPS is on in what the page shows although nothing that can be read says so.</summary>
    internal bool LdapsTurnedOn { get; private set; }

    /// <summary>The directory groups, or a part of them, are gone as well, so the directory lets in fewer people until an Admin sets them again.</summary>
    internal bool GroupsLost { get; private set; }

    private static DirectoryGroupSettings OnlyMapped() => new() { Enabled = true, DenyWhenNoMatch = true, Unreadable = true };
}
