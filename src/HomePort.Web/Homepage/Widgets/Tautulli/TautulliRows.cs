using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>The card's blocks, each with its own group (<c>homepageTautulli&lt;Block&gt;Auth</c>).</summary>
internal enum TautulliBlock
{
    Library,
    Views,
    Misc,
}

/// <summary>A home stat the card can show: Tautulli's id, its heading and the block and switch it belongs to.</summary>
internal sealed record TautulliStat(string Id, string Title, TautulliBlock Block, Func<TautulliSettings, bool> IsOn)
{
    /// <summary>Movies and TV: rows name a library item (and carry its section and artwork).</summary>
    public bool IsMedia => Block == TautulliBlock.Views;
}

/// <summary>
/// Which parts of Tautulli's stats a caller may see, and the rows that are left after the exclusion lists. Everything
/// here reads upstream JSON defensively: a field of the wrong type is a missing field, never an exception.
/// </summary>
internal static class TautulliRows
{
    public const int MaxTextLength = 500;

    /// <summary>Rows the card shows per list (the compat data has up to <see cref="TautulliClient.StatsCount"/>).</summary>
    public const int CardRows = 5;

    /// <summary>The artwork fields of a movie or TV row, as the compat data passes them on.</summary>
    public static readonly IReadOnlyList<string> ImageFields = ["thumb", "grandparent_thumb", "art"];

    public static readonly IReadOnlyList<TautulliStat> Stats =
    [
        new("top_movies", "Most watched movies", TautulliBlock.Views, s => s.TopMovies),
        new("popular_movies", "Most popular movies", TautulliBlock.Views, s => s.PopularMovies),
        new("top_tv", "Most watched TV", TautulliBlock.Views, s => s.TopTv),
        new("popular_tv", "Most popular TV", TautulliBlock.Views, s => s.PopularTv),
        new("top_users", "Most active users", TautulliBlock.Misc, s => s.TopUsers),
        new("top_platforms", "Most active platforms", TautulliBlock.Misc, s => s.TopPlatforms),
    ];

    public static int GroupOf(TautulliSettings settings, TautulliBlock block) => block switch
    {
        TautulliBlock.Library => settings.LibraryGroupId,
        TautulliBlock.Views => settings.ViewsGroupId,
        _ => settings.MiscGroupId,
    };

    public static bool Allows(TautulliSettings settings, TautulliBlock block, int callerGroupId) =>
        GroupLevels.Allows(callerGroupId, GroupOf(settings, block));

    public static bool ShowsLibraries(TautulliSettings settings, int callerGroupId) =>
        settings.Libraries && Allows(settings, TautulliBlock.Library, callerGroupId);

    public static bool Shows(TautulliStat stat, TautulliSettings settings, int callerGroupId) =>
        stat.IsOn(settings) && Allows(settings, stat.Block, callerGroupId);

    /// <summary>The stats the caller may see, in the card's order, each with its rows (at most <see cref="TautulliClient.StatsCount"/>).</summary>
    public static List<(TautulliStat Stat, string? StatType, List<JsonElement> Rows)> VisibleStats(JsonElement homeStats, TautulliSettings settings, int callerGroupId)
    {
        var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var stat in homeStats.EnumerateArray().Where(stat => stat.ValueKind == JsonValueKind.Object))
        {
            if (Text(stat, "stat_id", 100) is { Length: > 0 } id)
            {
                byId.TryAdd(id, stat);
            }
        }

        var excluded = TautulliSettings.SectionIds(settings.ViewingStatsExclude);
        var visible = new List<(TautulliStat, string?, List<JsonElement>)>();
        foreach (var stat in Stats.Where(stat => Shows(stat, settings, callerGroupId)))
        {
            if (!byId.TryGetValue(stat.Id, out var found))
            {
                continue;
            }

            var rows = found.TryGetProperty("rows", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Where(row => row.ValueKind == JsonValueKind.Object && (!stat.IsMedia || Included(row, excluded)))
                    .Take(TautulliClient.StatsCount)
                    .ToList()
                : [];
            visible.Add((stat, Text(found, "stat_type", 100), rows));
        }

        return visible;
    }

    /// <summary>The library rows the caller may see (none when the block is off or not theirs), without excluded sections.</summary>
    public static List<JsonElement> VisibleLibraries(JsonElement libraries, TautulliSettings settings, int callerGroupId)
    {
        if (!ShowsLibraries(settings, callerGroupId))
        {
            return [];
        }

        var excluded = TautulliSettings.SectionIds(settings.LibraryStatsExclude);
        return [.. libraries.EnumerateArray()
            .Where(row => row.ValueKind == JsonValueKind.Object && Included(row, excluded))
            .Take(TautulliClient.MaxLibraries)];
    }

    /// <summary>The artwork path the card shows for a movie or TV row: the show's poster for TV, else the item's.</summary>
    public static string? Image(JsonElement row)
    {
        var grandparent = Text(row, "grandparent_thumb", MaxTextLength);
        return TautulliClient.IsImagePath(grandparent) ? grandparent
            : Text(row, "thumb", MaxTextLength) is var thumb && TautulliClient.IsImagePath(thumb) ? thumb
            : null;
    }

    /// <summary>
    /// Every artwork path of the rows the caller's card or compat data contains (each visible movie and TV row, at most
    /// <see cref="TautulliClient.StatsCount"/> per list, after the block groups and exclusions): its <c>thumb</c>,
    /// <c>grandparent_thumb</c> and <c>art</c>. The only images the image proxy fetches for that caller.
    /// </summary>
    public static IReadOnlySet<string> ImagePaths(TautulliStats stats, TautulliSettings settings, int callerGroupId) =>
        stats is { Outcome: TautulliOutcome.Ok, HomeStats: { } home }
            ? VisibleStats(home, settings, callerGroupId).Where(stat => stat.Stat.IsMedia)
                .SelectMany(stat => stat.Rows)
                .SelectMany(row => ImageFields.Select(field => Text(row, field, MaxTextLength)))
                .Where(TautulliClient.IsImagePath).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);


    /// <summary>A string (or number) property, cut to <paramref name="maxLength"/>; null when missing or another type.</summary>
    public static string? Text(JsonElement item, string name, int maxLength = MaxTextLength)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return text is { Length: > 0 } && text.Length > maxLength ? text[..maxLength] : text;
    }

    /// <summary>A whole number (or a string holding one); null when missing, another type or out of range.</summary>
    public static long? Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var whole) => whole,
            JsonValueKind.Number when value.TryGetDouble(out var real) && real is > -9e18 and < 9e18 => (long)real,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>
    /// Whether a row survives an exclusion list. With a list, a row whose section isn't known is left out too: the list
    /// is there to hide things, so "unknown" mustn't mean "shown".
    /// </summary>
    private static bool Included(JsonElement row, IReadOnlySet<string> excluded) =>
        excluded.Count == 0 || (Text(row, "section_id", 20) is { Length: > 0 } section && !excluded.Contains(section));
}
