using System.Diagnostics.CodeAnalysis;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Components.Admin.Oidc;

/// <summary>One line of the group mapping editor: an identity provider group and the HomePort group it gives.</summary>
public sealed class GroupMappingRow
{
    public string Source { get; set; } = string.Empty;

    public int? GroupId { get; set; }

    public bool IsBlank => string.IsNullOrWhiteSpace(Source) && GroupId is null;
}

/// <summary>
/// The table editor's rows and the stored mappings (<see cref="OidcSettings.GroupMappings"/>, the JSON object Organizr and
/// the config API use) turned into each other. Order is kept both ways, which matters for "use the first match".
/// </summary>
internal static class GroupMappingRows
{
    public const int SourceLimit = 200;

    public static List<GroupMappingRow> From(IReadOnlyDictionary<string, int>? mappings) =>
        [.. (mappings ?? new Dictionary<string, int>()).Select(m => new GroupMappingRow { Source = m.Key, GroupId = m.Value })];

    /// <summary>What's wrong with <paramref name="row"/>, or null. Blank rows are fine: they're left out.</summary>
    public static string? Problem(GroupMappingRow row, IReadOnlyList<GroupMappingRow> rows)
    {
        if (row.IsBlank)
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

        // Sign-in compares groups case-insensitively, so "Family" and "family" are the same row (GroupMapper.Map).
        var first = rows.First(r => string.Equals(r.Source.Trim(), source, StringComparison.OrdinalIgnoreCase));
        return ReferenceEquals(first, row) ? null : "Already mapped above";
    }

    /// <summary>The mappings to store, or the first problem. Blank rows are skipped.</summary>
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
                mappings[row.Source.Trim()] = row.GroupId!.Value;
            }
        }

        return true;
    }
}
