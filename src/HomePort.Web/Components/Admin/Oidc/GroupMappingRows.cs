using System.Diagnostics.CodeAnalysis;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Components.Admin.Oidc;

/// <summary>One line of the group mapping editor: an identity provider group and the HomePort group it gives.</summary>
public sealed class GroupMappingRow
{
    public string Source { get; set; } = string.Empty;

    public int? GroupId { get; set; }

    /// <summary>The stored key this row was loaded from, exactly as stored; null for a row added in the editor.</summary>
    internal string? LoadedSource { get; init; }

    internal int? LoadedGroupId { get; init; }

    public bool IsBlank => string.IsNullOrWhiteSpace(Source) && GroupId is null;

    /// <summary>
    /// Loaded and not edited. Such a row goes back exactly as stored and is never checked: whatever the config API or an
    /// import accepted (keys differing only in case, blank or very long keys, spaces around them) stays as it was.
    /// </summary>
    public bool IsUntouched => LoadedSource is not null && Source == LoadedSource && GroupId == LoadedGroupId;

    /// <summary>The key it's stored under: as loaded when untouched, else trimmed.</summary>
    internal string Key => IsUntouched ? LoadedSource! : Source.Trim();
}

/// <summary>A provider that uses the shared mappings, and those of them that wait for an Admin there.</summary>
public sealed record HeldAtProvider(string Name, IReadOnlyCollection<string> Groups);

/// <summary>
/// The table editor's rows and the stored mappings (<see cref="OidcSettings.GroupMappings"/>, the JSON object Organizr and
/// the config API use) turned into each other. Order is kept both ways, which matters for "use the first match". Only
/// rows an admin added or edited are checked and trimmed; loaded rows go back as they were.
/// </summary>
internal static class GroupMappingRows
{
    public const int SourceLimit = 200;

    public static List<GroupMappingRow> From(IReadOnlyDictionary<string, int>? mappings) =>
        [.. (mappings ?? new Dictionary<string, int>()).Select(m => new GroupMappingRow { Source = m.Key, GroupId = m.Value, LoadedSource = m.Key, LoadedGroupId = m.Value })];

    /// <summary>What's wrong with an added or edited <paramref name="row"/>, or null. Blank and untouched rows are fine.</summary>
    public static string? Problem(GroupMappingRow row, IReadOnlyList<GroupMappingRow> rows)
    {
        if (row.IsBlank || row.IsUntouched)
        {
            return null;
        }

        var source = row.Source.Trim();
        if (source.Length == 0)
        {
            return "Enter the identity provider's group name or id";
        }

        if (source.Length > SourceLimit)
        {
            return $"Use at most {SourceLimit} characters";
        }

        if (row.GroupId is null)
        {
            return "Pick a HomePort group";
        }

        // Sign-in compares groups case-insensitively (GroupMapper.Map), so an edited "family" next to "Family" would be
        // ignored. Untouched rows always stay, so a clash with one counts wherever it is; between edited rows the later one.
        var before = true;
        foreach (var other in rows)
        {
            if (ReferenceEquals(other, row))
            {
                before = false;
                continue;
            }

            if (!other.IsBlank && (other.IsUntouched || before) && string.Equals(other.Key.Trim(), source, StringComparison.OrdinalIgnoreCase))
            {
                return "Already mapped";
            }
        }

        return null;
    }

    /// <summary>The mappings to store, or the first problem. Blank rows are skipped, untouched rows kept exactly.</summary>
    public static bool TryBuild(IReadOnlyList<GroupMappingRow> rows, out Dictionary<string, int> mappings, [NotNullWhen(false)] out string? error)
    {
        mappings = [];
        error = null;
        foreach (var row in rows)
        {
            if (Problem(row, rows) is { } problem)
            {
                error = $"Group mappings: {problem}.";
                mappings = [];
                return false;
            }

            if (!row.IsBlank)
            {
                mappings[row.Key] = row.GroupId!.Value;
            }
        }

        return true;
    }

    /// <summary>
    /// The group sign-in really gives for <paramref name="mapped"/> (null when no mapping matched), the way
    /// <c>OidcAccounts.ExistingGroupAsync</c> picks it: that group if it still exists, else the configured default if it
    /// exists, else the group marked default, else User.
    /// </summary>
    public static int GroupSignInGives(int? mapped, int? defaultGroupId, IReadOnlyList<Group> groups)
    {
        foreach (var candidate in new[] { mapped, defaultGroupId })
        {
            if (candidate is { } id && groups.Any(g => g.Id == id))
            {
                return id;
            }
        }

        return groups.FirstOrDefault(g => g.IsDefault)?.Id ?? GroupLevels.User;
    }

    /// <summary>What happens to someone no mapping matches, for the preview: "new accounts join User, …".</summary>
    public static string Fallback(int? defaultGroupId, IReadOnlyList<Group> groups)
    {
        var name = GroupLabels.Name(GroupSignInGives(null, defaultGroupId, groups), groups);
        var chosen = defaultGroupId is { } id && groups.Any(g => g.Id == id);
        return $"new accounts join {(chosen ? name : $"the default group, {name}")}, and people who already have an account keep their group.";
    }

    /// <summary>
    /// The stored keys (trimmed, blank ones left out) whose group no longer exists, in order. With
    /// <paramref name="firstKeyWins"/> (single sign-on, <c>GroupMapper.Map</c>) keys are taken the way sign-in takes them:
    /// trimmed, without case, the first one winning, so a later twin that sign-in ignores never counts. The directory
    /// mapping checks every key (<c>DirectoryGroupMapper.Decide</c>), so there every key counts.
    /// </summary>
    public static List<string> Stale(IReadOnlyDictionary<string, int> mappings, IReadOnlyList<Group> groups, bool firstKeyWins = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stale = new List<string>();
        foreach (var (key, id) in mappings)
        {
            var source = key.Trim();
            if (source.Length > 0 && (seen.Add(source) || !firstKeyWins) && groups.All(g => g.Id != id))
            {
                stale.Add(source);
            }
        }

        return stale;
    }

    /// <summary>
    /// The mappings sign-in would use with the rows as they are now (OidcFlow): the valid rows under their stored keys,
    /// or <paramref name="inherited"/> (a provider's page: the global mappings) when there are none.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Effective(IReadOnlyList<GroupMappingRow> rows, IReadOnlyDictionary<string, int>? inherited)
    {
        var own = new Dictionary<string, int>();
        foreach (var row in rows.Where(r => !r.IsBlank && Problem(r, rows) is null))
        {
            own[row.Key] = row.GroupId!.Value;
        }

        return own.Count == 0 && inherited is { Count: > 0 } ? inherited : own;
    }

    /// <summary>
    /// Who goes where, built the way sign-in builds its table: keys trimmed, blank ones left out. With
    /// <paramref name="firstKeyWins"/> (single sign-on, <c>GroupMapper.Map</c>) keys are compared without case and the
    /// first one wins; keys that lose to an earlier twin come back as <c>Ignored</c>. The directory mapping checks every
    /// key (<c>DirectoryGroupMapper.Decide</c>), so there every key is listed and none is ignored.
    /// </summary>
    public static (List<(int GroupId, List<string> Sources)> Destinations, List<string> Ignored) Destinations(IReadOnlyDictionary<string, int> mappings, bool firstKeyWins = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new List<(string Source, int GroupId)>();
        var ignored = new List<string>();
        foreach (var (key, id) in mappings)
        {
            var source = key.Trim();
            if (source.Length == 0)
            {
                // Never matches anyone (sign-in skips empty group names); stored as it was, but not listed.
                continue;
            }

            if (seen.Add(source) || !firstKeyWins)
            {
                used.Add((source, id));
            }
            else
            {
                ignored.Add(source);
            }
        }

        var destinations = used.GroupBy(u => u.GroupId).Select(g => (g.Key, g.Select(u => u.Source).ToList())).ToList();
        return (destinations, ignored);
    }
}