using System.Text.Json;
using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The question the single sign-on pages ask before a save that makes people Admins or Co-Admins, as Directory groups
/// does (<see cref="DirectoryGroups.DirectoryGroupsAdmin"/>). Only the question: the server confirms who's asking anyway.
/// </summary>
internal static class OidcAdminRights
{
    /// <summary>Who gets admin rights under <paramref name="after"/>, when that isn't what <paramref name="before"/> says; else null.</summary>
    public static string? Question(OidcSettings? before, OidcSettings after) =>
        Question(before is { Enabled: true } ? Grants(before.GroupMappings, before.DefaultGroupId, before.GroupClaim) : null,
            after.Enabled ? Grants(after.GroupMappings, after.DefaultGroupId, after.GroupClaim) : null);

    /// <summary>The same for one provider's own mappings, which replace or join the shared ones.</summary>
    public static string? Question(OidcProviderSettings? before, OidcProviderSettings after) =>
        Question(before is { Enabled: true } ? Grants(before.GroupMappings, null, before.GroupClaim) : null,
            after.Enabled ? Grants(after.GroupMappings, null, after.GroupClaim) : null);

    private sealed record Rights(string Claim, SortedDictionary<string, int> Mappings, int? DefaultGroup);

    private static Rights? Grants(Dictionary<string, int>? mappings, int? defaultGroup, string claim)
    {
        var privileged = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (group, level) in mappings ?? [])
        {
            if (GroupLevels.Allows(level, GroupLevels.CoAdmin))
            {
                privileged[group.Trim()] = level;
            }
        }

        var everyoneElse = defaultGroup is { } id && GroupLevels.Allows(id, GroupLevels.CoAdmin) ? defaultGroup : null;
        return privileged.Count == 0 && everyoneElse is null ? null : new Rights(claim.Trim(), privileged, everyoneElse);
    }

    private static string? Question(Rights? before, Rights? after)
    {
        if (after is null || JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after))
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var (level, role) in new[] { (GroupLevels.Admin, "an Admin"), (GroupLevels.CoAdmin, "a Co-Admin") })
        {
            var groups = after.Mappings.Where(m => m.Value == level).Select(m => $"\"{m.Key}\"").ToList();
            if (groups.Count > 0)
            {
                parts.Add($"everyone in {Join(groups, "or")} becomes {role}");
            }

            if (after.DefaultGroup == level)
            {
                parts.Add($"everyone no mapping matches becomes {role}");
            }
        }

        return $"With these settings, {Join(parts, "and")} at their next single sign-on. Admins control all of HomePort and Co-Admins most of it: only confirm if you trust them with that.";
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
}
