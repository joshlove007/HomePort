using HomePort.Data;

namespace HomePort.Web.Plugins.Invites;

/// <summary>
/// The Invites plugin's settings section <c>invites</c> (docs/import.md). Organizr's Plex, Emby, Komga and Nextcloud
/// provisioning keys stay in the unmapped bag: HomePort's invites create HomePort accounts only (for now).
/// </summary>
internal sealed class InvitesSettings
{
    public const string Section = "invites";

    public const int MaxExpiryDays = 365;

    public const int MaxUsesLimit = 100;

    /// <summary><c>INVITES-enabled</c>: without it the routes do nothing and codes can't be redeemed.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>INVITES-Auth-include</c>: the least privileged group that may make invites.</summary>
    public int ManageGroupId { get; set; } = GroupLevels.CoAdmin;

    /// <summary><c>INVITES-maximum-invites</c>: unused invites one person below Co-Admin may have at a time; 0 is no limit.</summary>
    public int MaximumInvites { get; set; }

    /// <summary><c>INVITES-allow-delete-include</c>: people below Co-Admin may delete their own invites.</summary>
    public bool AllowDelete { get; set; }

    /// <summary>The group new invites offer first; null is the group flagged default.</summary>
    public int? DefaultGroupId { get; set; }

    /// <summary>How long new invites last unless their maker says otherwise.</summary>
    public int ExpiryDays { get; set; } = 7;
}
