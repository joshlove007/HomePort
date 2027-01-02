using System.Text.Json.Serialization;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>
/// HomePort's own: which HomePort group directory accounts get from their directory groups. Stored as the <c>groups</c>
/// property of the <c>ldap</c> settings section (<see cref="LdapSettings.Groups"/>), so it changes with the directory.
/// </summary>
internal sealed class DirectoryGroupSettings
{
    /// <summary>Apply the mapping at every directory sign-in and in the scheduled directory refresh.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Directory group (a DN, or a name: <c>cn</c> or <c>sAMAccountName</c>) to HomePort group id, in the order the
    /// admin listed them. Several matches: the most privileged HomePort group wins, the earlier mapping on a tie.
    /// </summary>
    public Dictionary<string, int> Mappings { get; set; } = [];

    /// <summary>Also count groups people are in through other groups (Active Directory's in-chain rule).</summary>
    public bool NestedGroups { get; set; }

    /// <summary>The group for directory accounts no mapping matches; null keeps their group (new accounts: the default group).</summary>
    public int? DefaultGroupId { get; set; }

    /// <summary>Refuse a directory sign-in when no mapping matches (wins over <see cref="DefaultGroupId"/>).</summary>
    public bool DenyWhenNoMatch { get; set; }

    /// <summary>
    /// Some of this couldn't be read when the directory was repaired, so it refuses more people than it was meant to. Until an
    /// Admin saves it again, whoever it refuses keeps their sessions and password, and it's nobody's way in for sure.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unreadable { get; set; }

    /// <summary>Whether the group lookup is worth doing: switched on and something to apply.</summary>
    [JsonIgnore]
    public bool InUse => Enabled && (Mappings.Count > 0 || DefaultGroupId is not null || DenyWhenNoMatch);

    /// <summary>What to ask the directory for, given its type (only Active Directory follows nested groups).</summary>
    public LdapGroupQuery? Query(LdapSettings ldap) =>
        InUse ? new LdapGroupQuery(NestedGroups && ldap.DirectoryType is not ("openLdap" or "freeIpa")) : null;
}
