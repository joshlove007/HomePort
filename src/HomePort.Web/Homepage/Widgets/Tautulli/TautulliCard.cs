using System.Globalization;
using System.Text.Json;
using HomePort.Integrations.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>
/// The card's JSON: the libraries and lists the caller may see, formatted for display. Artwork only ever points at
/// HomePort's gated image proxy; user pictures (on plex.tv) aren't shown.
/// </summary>
internal static class TautulliCard
{
    /// <summary>Rows shown per list on the card (the compat route has all of them).</summary>
    public const int RowsPerList = 5;

    private const int ImageHeight = 300, ImageWidth = 200;

    public static object Build(TautulliStats stats, TautulliSettings settings, int callerGroupId)
    {
        var libraries = TautulliRows.VisibleLibraries(stats.Libraries!.Value, settings, callerGroupId).Select(Library).ToList();
        var lists = TautulliRows.VisibleStats(stats.HomeStats!.Value, settings, callerGroupId)
            .Select(stat => new
            {
                title = stat.Stat.Title,
                rows = stat.Rows.Take(RowsPerList).Select((row, index) => Row(stat.Stat, stat.StatType, row, index + 1, settings)).ToList(),
            })
            .ToList();
        var showLibraries = TautulliRows.ShowsLibraries(settings, callerGroupId);
        return new
        {
            title = string.IsNullOrWhiteSpace(settings.Header) ? "Tautulli" : settings.Header,
            showTitle = settings.HeaderToggle,
            showLibraries,
            libraries,
            noLibraries = showLibraries && libraries.Count == 0,
            lists,
            nothing = !showLibraries && lists.Count == 0,
        };
    }

    private static object Library(JsonElement row)
    {
        var kind = (TautulliRows.Text(row, "section_type", 20) ?? string.Empty).ToLowerInvariant();
        var count = TautulliRows.Number(row, "count");
        var parents = TautulliRows.Number(row, "parent_count");
        var children = TautulliRows.Number(row, "child_count");
        string?[] counts = kind switch
        {
            "movie" => [Count(count, "movie", "movies")],
            "show" => [Count(count, "show", "shows"), Count(parents, "season", "seasons"), Count(children, "episode", "episodes")],
            "artist" => [Count(count, "artist", "artists"), Count(parents, "album", "albums"), Count(children, "track", "tracks")],
            "photo" => [Count(count, "album", "albums"), Count(children, "photo", "photos")],
            _ => [Count(count, "item", "items")],
        };
        return new
        {
            name = TautulliRows.Text(row, "section_name", 200) ?? string.Empty,
            counts = string.Join(" · ", counts.OfType<string>()),
            plays = Count(TautulliRows.Number(row, "plays"), "play", "plays"),
        };
    }

    private static object Row(TautulliStat stat, string? statType, JsonElement row, int rank, TautulliSettings settings)
    {
        var image = stat.IsMedia ? TautulliRows.Image(row) : null;
        return new
        {
            rank,
            name = Name(stat, row, settings),
            year = stat.IsMedia && stat.Id.EndsWith("movies", StringComparison.Ordinal) ? TautulliRows.Text(row, "year", 10) : null,
            detail = Detail(stat, statType, row),
            image = image is null ? null : ImageUrl(image),
            noImage = stat.IsMedia && image is null,
        };
    }

    private static string Name(TautulliStat stat, JsonElement row, TautulliSettings settings) => stat.Id switch
    {
        "top_users" when settings.FriendlyName => TautulliRows.Text(row, "friendly_name", 200) ?? TautulliRows.Text(row, "user", 200),
        "top_users" => TautulliRows.Text(row, "user", 200) ?? TautulliRows.Text(row, "friendly_name", 200),
        "top_platforms" => TautulliRows.Text(row, "platform_name", 200) ?? TautulliRows.Text(row, "platform", 200),
        _ => TautulliRows.Text(row, "title", 200),
    } ?? string.Empty;

    private static string? Detail(TautulliStat stat, string? statType, JsonElement row) =>
        stat.Id.StartsWith("popular", StringComparison.Ordinal) ? Count(TautulliRows.Number(row, "users_watched"), "viewer", "viewers")
        : statType == "total_duration" ? Duration(TautulliRows.Number(row, "total_duration"))
        : Count(TautulliRows.Number(row, "total_plays"), "play", "plays");

    /// <summary>A relative URL of HomePort's image proxy for a Plex artwork path; the API key is added on the server.</summary>
    internal static string ImageUrl(string path) =>
        string.Create(CultureInfo.InvariantCulture,
            $"api/v2/homepage/image?source={TautulliWidget.TypeId}&img={Uri.EscapeDataString(path)}&height={ImageHeight}&width={ImageWidth}&key=tautulli");

    internal static string? Count(long? value, string one, string many) =>
        value is not { } count || count < 0 ? null : count == 1 ? $"1 {one}" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} {many}";

    /// <summary>Seconds as "3d 4h", "5h 12m" or "12m".</summary>
    internal static string? Duration(long? seconds)
    {
        if (seconds is not { } value || value < 0)
        {
            return null;
        }

        var time = TimeSpan.FromSeconds(Math.Min(value, (long)TimeSpan.MaxValue.TotalSeconds - 1));
        return time.TotalDays >= 1 ? $"{(long)time.TotalDays}d {time.Hours}h"
            : time.TotalHours >= 1 ? $"{time.Hours}h {time.Minutes}m"
            : $"{time.Minutes}m";
    }
}
