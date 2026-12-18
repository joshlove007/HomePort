using System.Globalization;
using System.Text.Json;

namespace HomePort.Integrations.Plex;

/// <summary>
/// One item from Plex Media Server's JSON (<c>MediaContainer.Metadata[]</c>): a movie, episode, season, show, track,
/// album, clip or playlist, and for a playing session its user, player, session and transcode details. Only the fields
/// the homepage uses are read, leniently: Plex sends some ids as strings in one place and numbers in another.
/// </summary>
public sealed record PlexMetadata
{
    public string? RatingKey { get; init; }

    public string? Key { get; init; }

    public string? Type { get; init; }

    public string? Title { get; init; }

    public string? ParentTitle { get; init; }

    public string? GrandparentTitle { get; init; }

    public string? GrandparentRatingKey { get; init; }

    public int? Index { get; init; }

    public int? ParentIndex { get; init; }

    public int? Year { get; init; }

    public string? Summary { get; init; }

    public string? Thumb { get; init; }

    public string? Art { get; init; }

    public string? ParentThumb { get; init; }

    public string? GrandparentThumb { get; init; }

    public string? GrandparentArt { get; init; }

    public string? LibrarySectionId { get; init; }

    /// <summary>Unix seconds.</summary>
    public long? AddedAt { get; init; }

    /// <summary>Milliseconds.</summary>
    public long? ViewOffset { get; init; }

    /// <summary>Milliseconds.</summary>
    public long? Duration { get; init; }

    /// <summary>Plex's <c>guid</c> (<c>plex://movie/...</c>).</summary>
    public string? ItemGuid { get; init; }

    public double? Rating { get; init; }

    public string? OriginallyAvailableAt { get; init; }

    public string? Studio { get; init; }

    public string? Tagline { get; init; }

    public string? PlaylistType { get; init; }

    public IReadOnlyList<string> Genres { get; init; } = [];

    public IReadOnlyList<PlexRole> Roles { get; init; } = [];

    public PlexUser? User { get; init; }

    public PlexPlayer? Player { get; init; }

    public PlexSession? Session { get; init; }

    public PlexTranscode? Transcode { get; init; }

    public PlexMedia? Media { get; init; }

    internal static PlexMetadata Parse(JsonElement item) => new()
    {
        RatingKey = PlexJson.Text(item, "ratingKey"),
        Key = PlexJson.Text(item, "key"),
        Type = PlexJson.Text(item, "type"),
        Title = PlexJson.Text(item, "title"),
        ParentTitle = PlexJson.Text(item, "parentTitle"),
        GrandparentTitle = PlexJson.Text(item, "grandparentTitle"),
        GrandparentRatingKey = PlexJson.Text(item, "grandparentRatingKey"),
        Index = PlexJson.Int(item, "index"),
        ParentIndex = PlexJson.Int(item, "parentIndex"),
        Year = PlexJson.Int(item, "year"),
        Summary = PlexJson.Text(item, "summary"),
        Thumb = PlexJson.Text(item, "thumb"),
        Art = PlexJson.Text(item, "art"),
        ParentThumb = PlexJson.Text(item, "parentThumb"),
        GrandparentThumb = PlexJson.Text(item, "grandparentThumb"),
        GrandparentArt = PlexJson.Text(item, "grandparentArt"),
        LibrarySectionId = PlexJson.Text(item, "librarySectionID"),
        AddedAt = PlexJson.Number(item, "addedAt"),
        ViewOffset = PlexJson.Number(item, "viewOffset"),
        Duration = PlexJson.Number(item, "duration"),
        ItemGuid = PlexJson.Text(item, "guid"),
        Rating = PlexJson.Decimal(item, "rating") ?? PlexJson.Decimal(item, "audienceRating"),
        OriginallyAvailableAt = PlexJson.Text(item, "originallyAvailableAt"),
        Studio = PlexJson.Text(item, "studio"),
        Tagline = PlexJson.Text(item, "tagline"),
        PlaylistType = PlexJson.Text(item, "playlistType"),
        Genres = [.. PlexJson.Objects(item, "Genre").Select(genre => PlexJson.Text(genre, "tag")).OfType<string>()],
        Roles = [.. PlexJson.Objects(item, "Role").Select(role => new PlexRole(PlexJson.Text(role, "tag"), PlexJson.Text(role, "role"), PlexJson.Text(role, "thumb")))],
        User = PlexJson.Object(item, "User") is { } user ? new PlexUser(PlexJson.Text(user, "title"), PlexJson.Text(user, "thumb")) : null,
        Player = PlexJson.Object(item, "Player") is { } player
            ? new PlexPlayer(PlexJson.Text(player, "address"), PlexJson.Text(player, "device"), PlexJson.Text(player, "machineIdentifier"),
                PlexJson.Text(player, "platform"), PlexJson.Text(player, "product"), PlexJson.Text(player, "state"))
            : null,
        Session = PlexJson.Object(item, "Session") is { } session
            ? new PlexSession(PlexJson.Text(session, "id"), PlexJson.Number(session, "bandwidth"), PlexJson.Text(session, "location"))
            : null,
        Transcode = PlexJson.Object(item, "TranscodeSession") is { } transcode
            ? new PlexTranscode(PlexJson.Decimal(transcode, "progress"), PlexJson.Flag(transcode, "throttled"), PlexJson.Text(transcode, "videoDecision"),
                PlexJson.Text(transcode, "audioDecision"), PlexJson.Text(transcode, "sourceVideoCodec"), PlexJson.Text(transcode, "videoCodec"),
                PlexJson.Text(transcode, "audioCodec"), PlexJson.Text(transcode, "sourceAudioCodec"), PlexJson.Text(transcode, "container"),
                PlexJson.Int(transcode, "audioChannels"))
            : null,
        Media = PlexJson.Objects(item, "Media").FirstOrDefault() is { ValueKind: JsonValueKind.Object } media
            ? new PlexMedia(PlexJson.Text(media, "videoResolution"), PlexJson.Text(media, "container"), PlexJson.Text(media, "videoCodec"),
                PlexJson.Text(media, "audioCodec"), PlexJson.Int(media, "audioChannels"),
                PlexJson.Objects(media, "Part").Select(part => PlexJson.Text(part, "decision")).FirstOrDefault())
            : null,
    };
}

public sealed record PlexRole(string? Name, string? Role, string? Thumb);

public sealed record PlexUser(string? Title, string? Thumb);

/// <summary><see cref="State"/> is <c>playing</c>, <c>paused</c> or <c>buffering</c>.</summary>
public sealed record PlexPlayer(string? Address, string? Device, string? MachineIdentifier, string? Platform, string? Product, string? State);

/// <summary><see cref="Location"/> is <c>lan</c> or <c>wan</c>; bandwidth in kbit/s.</summary>
public sealed record PlexSession(string? Id, long? Bandwidth, string? Location);

/// <summary>Decisions are <c>transcode</c>, <c>copy</c> or <c>directplay</c>; progress is how far the transcoder is, in percent.</summary>
public sealed record PlexTranscode(
    double? Progress, bool Throttled, string? VideoDecision, string? AudioDecision, string? SourceVideoCodec, string? VideoCodec,
    string? AudioCodec, string? SourceAudioCodec, string? Container, int? AudioChannels);

/// <summary>The first media version, and its first part's decision for a playing session.</summary>
public sealed record PlexMedia(string? VideoResolution, string? Container, string? VideoCodec, string? AudioCodec, int? AudioChannels, string? PartDecision);

/// <summary>A library: its section id (<c>key</c>), title and type (<c>movie</c>, <c>show</c>, <c>artist</c>, <c>photo</c>).</summary>
public sealed record PlexLibrarySection(string Id, string Title, string Type);

/// <summary>Lenient readers for Plex JSON.</summary>
internal static class PlexJson
{
    public static JsonElement? Object(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    /// <summary>The objects in an array property (Plex sends a single object for some one-element lists).</summary>
    public static IEnumerable<JsonElement> Objects(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Where(element => element.ValueKind == JsonValueKind.Object),
            JsonValueKind.Object => [value],
            _ => [],
        };
    }

    public static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    public static long? Number(JsonElement parent, string name) =>
        Decimal(parent, name) is { } number && double.IsFinite(number) && Math.Abs(number) < 9e18 ? (long)number : null;

    /// <summary>A whole number that fits in an int; anything else is null.</summary>
    public static int? Int(JsonElement parent, string name) =>
        Number(parent, name) is { } number && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;

    public static double? Decimal(JsonElement parent, string name) =>
        Text(parent, name) is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    public static bool Flag(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || (value.ValueKind is JsonValueKind.Number or JsonValueKind.String && Text(parent, name) is "1" or "true"));
}
