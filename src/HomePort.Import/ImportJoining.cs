using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomePort.Import;

/// <summary>
/// People from Organizr who would get into a group set up in HomePort, because it has the level of their Organizr group.
/// That gives them access, so an import only goes ahead when the Admin agreed to exactly this (<see cref="KeyOf"/>) or named
/// the group on the command line.
/// </summary>
/// <param name="Level">The group's id and level.</param>
/// <param name="Group">Its name in HomePort.</param>
/// <param name="InOrganizr">What Organizr calls the group of that level; null when it has none.</param>
/// <param name="People">Everyone who isn't in the group yet, by user name.</param>
/// <param name="Apps">The gated apps the group may open.</param>
/// <param name="Tabs">The tabs the group sees after the import.</param>
public sealed record ImportJoining(int Level, string Group, string? InOrganizr, IReadOnlyList<string> People, IReadOnlyList<string> Apps, IReadOnlyList<string> Tabs)
{
    /// <summary>Admins and Co-Admins (however the group is called) get HomePort's admin pages too.</summary>
    public bool OpensAdmin => Level <= Data.GroupLevels.CoAdmin;

    public string PeopleText => People.Count == 1 ? "1 person" : string.Create(CultureInfo.InvariantCulture, $"{People.Count} people");

    /// <summary>What was shown, to compare with what an import is about to do. Null when nobody joins such a group.</summary>
    public static string? KeyOf(IReadOnlyCollection<ImportJoining> joining) =>
        joining.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(joining)));

    /// <summary>For the command line: every group with everyone who'd get in.</summary>
    internal IEnumerable<string> Lines()
    {
        var level = Level.ToString(CultureInfo.InvariantCulture);
        yield return InOrganizr is null ? $"'{Group}' (level {level})" : $"'{Group}' (level {level}, '{InOrganizr}' in Organizr)";
        yield return $"  {PeopleText}: {string.Join(", ", People)}";
        yield return $"  Apps behind the gate: {(Apps.Count == 0 ? "none" : string.Join(", ", Apps))}";
        yield return $"  Tabs: {(Tabs.Count == 0 ? "none" : string.Join(", ", Tabs))}";
        if (OpensAdmin)
        {
            yield return "  HomePort's admin pages";
        }
    }
}
