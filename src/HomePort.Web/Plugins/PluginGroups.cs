using HomePort.Data;

namespace HomePort.Web.Plugins;

/// <summary>
/// The groups the plugins' "who may" settings accept, shared by their admin pages and <c>PUT /api/v2/config</c>.
/// <paramref name="groups"/> are the ids of the groups that exist.
/// </summary>
internal static class PluginGroups
{
    public const string InvitesKey = "INVITES-Auth-include";
    public const string HealthChecksKey = "HEALTHCHECKS-Auth-include";
    public const string ChatKey = "CHAT-Auth-include";

    /// <summary>Who may make invites: a real group, not Guest (and not "anyone signed in").</summary>
    public static bool IsInviteManagers(int id, ICollection<int> groups) => id is not (GroupLevels.Guest or GroupLevels.AnySignedIn) && groups.Contains(id);

    /// <summary>Who may start a health check run: a real group, not Guest.</summary>
    public static bool IsHealthCheckRunners(int id, ICollection<int> groups) => id != GroupLevels.Guest && groups.Contains(id);

    /// <summary>Who may chat: anyone signed in, or a real group other than Guest.</summary>
    public static bool IsChatGroup(int id, ICollection<int> groups) => id == GroupLevels.AnySignedIn || (id != GroupLevels.Guest && groups.Contains(id));

    /// <summary>The check for a plugin's config key, or null when the key isn't one of these.</summary>
    public static Func<int, ICollection<int>, bool>? ForConfigKey(string key) => key switch
    {
        InvitesKey => IsInviteManagers,
        HealthChecksKey => IsHealthCheckRunners,
        ChatKey => IsChatGroup,
        _ => null,
    };
}
