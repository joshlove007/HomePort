using System.Reflection;

namespace HomePort.Web.Icons;

/// <summary>
/// The app logos of homarr-labs/dashboard-icons (Apache-2.0) by name, for the admin icon picker: search, and a
/// suggestion from a tab's name ("Home Assistant" is <c>home-assistant</c>). Only the names are bundled
/// (<c>Icons/DashboardIcons/dashboard-icons.txt</c>, refreshed by the script next to it); the images come from the CDN
/// (<see cref="Tabs.TabIcons"/>).
/// </summary>
internal static class DashboardIcons
{
    private static readonly Lazy<string[]> Names = new(Load);
    private static readonly Lazy<HashSet<string>> NameSet = new(() => new HashSet<string>(Names.Value, StringComparer.Ordinal));

    /// <summary>Logos whose name matches <paramref name="query"/>: the exact name first, then names starting with it, then the rest.</summary>
    public static IReadOnlyList<string> Search(string? query, int max)
    {
        var key = Normalize(query);
        if (key.Length == 0)
        {
            return [];
        }

        var compact = key.Replace("-", string.Empty, StringComparison.Ordinal);
        return
        [
            .. Names.Value
                .Select(name => (name, rank: Rank(name, key, compact)))
                .Where(match => match.rank >= 0)
                .OrderBy(match => match.rank)
                .ThenBy(match => match.name.Length)
                .ThenBy(match => match.name, StringComparer.Ordinal)
                .Take(max)
                .Select(match => match.name),
        ];
    }

    /// <summary>Whether dashboard-icons has a logo called <paramref name="name"/> (exactly, as listed).</summary>
    public static bool Has(string name) => NameSet.Value.Contains(name);

    /// <summary>Every logo name, as listed.</summary>
    public static IReadOnlyList<string> All => Names.Value;

    /// <summary>The logo named like <paramref name="tabName"/>, if there is one ("Sonarr" gives <c>sonarr</c>).</summary>
    public static string? Suggest(string? tabName)
    {
        var key = Normalize(tabName);
        if (key.Length == 0)
        {
            return null;
        }

        var compact = key.Replace("-", string.Empty, StringComparison.Ordinal);
        return Names.Value.FirstOrDefault(name => name == key) ??
               Names.Value.FirstOrDefault(name => name.Replace("-", string.Empty, StringComparison.Ordinal) == compact);
    }

    private static int Rank(string name, string key, string compact)
    {
        if (name == key)
        {
            return 0;
        }

        if (name.StartsWith(key, StringComparison.Ordinal))
        {
            return 1;
        }

        if (name.Contains(key, StringComparison.Ordinal))
        {
            return 2;
        }

        return compact.Length > 2 && name.Replace("-", string.Empty, StringComparison.Ordinal).Contains(compact, StringComparison.Ordinal) ? 3 : -1;
    }

    /// <summary>Lower case, spaces and underscores as dashes, anything else that can't be in a name dropped.</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var chars = text.Trim().ToLowerInvariant()
            .Select(c => c is ' ' or '_' or '.' ? '-' : c)
            .Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            .ToArray();
        return new string(chars).Trim('-');
    }

    private static string[] Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DashboardIcons.txt");
        if (stream is null)
        {
            return [];
        }

        using var reader = new StreamReader(stream);
        return
        [
            .. reader.ReadToEnd()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => !line.StartsWith('#')),
        ];
    }
}
