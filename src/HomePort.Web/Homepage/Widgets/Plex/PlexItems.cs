using System.Globalization;
using System.Security.Cryptography;
using HomePort.Integrations;
using HomePort.Integrations.Plex;
using HomePort.Web.Homepage.Widgets.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>What the caller may see and how links and images are built, for <see cref="PlexItems.From"/>.</summary>
/// <param name="ShowUser">Whether user names (and avatars) are filled in.</param>
/// <param name="ShowAddress">Whether players' IP addresses are filled in.</param>
/// <param name="Now">Unix seconds.</param>
/// <param name="Names">Tautulli's friendly names by Plex user name, when the settings use them.</param>
internal sealed record PlexView(PlexSettings Settings, string MachineId, bool ShowUser, bool ShowAddress, long Now, IReadOnlyDictionary<string, string>? Names = null);

/// <summary>Turns Plex's items into <see cref="PlexItem"/>s: titles per type, progress, links and image proxy URLs.</summary>
internal static class PlexItems
{
    public const string HiddenAddress = "x.x.x.x";

    /// <summary>Artwork of items this new may not be generated yet, so they get the placeholder (it would be cached for a week).</summary>
    public const int NewItemSeconds = 300;

    /// <summary>Organizr's display sizes (height x width), multiplied by <see cref="PlexSettings.CacheImageSize"/>.</summary>
    private const int ListHeight = 300, ListWidth = 200, NowPlayingHeight = 675, NowPlayingWidth = 1200;

    public static PlexItem From(PlexMetadata item, PlexView view)
    {
        var originalType = item.Type ?? string.Empty;
        var (title, secondary, nowPlayingTitle, nowPlayingBottom) = Titles(item);
        var ratingKey = item.RatingKey ?? string.Empty;
        var thumb = originalType switch
        {
            "episode" => item.GrandparentThumb ?? item.ParentThumb ?? item.Thumb,
            "season" => item.Thumb ?? item.ParentThumb,
            "track" => item.ParentThumb ?? item.Thumb,
            _ => item.Thumb,
        } ?? string.Empty;
        var art = originalType switch
        {
            "episode" => item.GrandparentArt ?? item.Art ?? item.Thumb,
            "track" => item.GrandparentArt ?? item.Art ?? item.ParentThumb,
            _ => item.Art ?? item.Thumb,
        } ?? string.Empty;
        // Compared without subtracting the item's value, so a nonsense timestamp from Plex can't overflow.
        var fresh = item.AddedAt is { } added && added > view.Now - NewItemSeconds;
        var scale = Math.Clamp(view.Settings.CacheImageSize, 1, 3);
        var listKey = thumb.Length > 0 && ratingKey.Length > 0 ? $"{ratingKey}-list" : "no-list";
        var nowPlayingKey = art.Length > 0 && ratingKey.Length > 0 ? $"{ratingKey}-np" : "no-np";
        var session = item.Player is not null;
        var tab = TabBase(view.Settings.TabUrl);
        var duration = item.Duration ?? 0;

        return new PlexItem
        {
            Type = originalType switch
            {
                "movie" => "movie",
                "episode" or "season" or "show" => "tv",
                "track" or "album" or "artist" => "music",
                _ => "clip",
            },
            OriginalType = originalType,
            Title = title,
            SecondaryTitle = secondary,
            Summary = item.Summary ?? string.Empty,
            NowPlayingTitle = nowPlayingTitle,
            NowPlayingBottom = nowPlayingBottom,
            RatingKey = ratingKey,
            MetadataKey = ratingKey,
            Uid = ratingKey,
            Thumb = thumb,
            NowPlayingThumb = art,
            Key = listKey,
            NowPlayingKey = nowPlayingKey,
            ImageURL = ImageUrl(fresh ? null : thumb, listKey, ListHeight * scale, ListWidth * scale),
            NowPlayingImageURL = ImageUrl(fresh ? null : art, nowPlayingKey, NowPlayingHeight * scale, NowPlayingWidth * scale),
            OriginalImage = ImageUrl(fresh ? null : thumb, $"{listKey}${Nonce()}", ListHeight * scale, ListWidth * scale),
            NowPlayingOriginalImage = ImageUrl(fresh ? null : art, $"{nowPlayingKey}${Nonce()}", NowPlayingHeight * scale, NowPlayingWidth * scale),
            Elapsed = item.ViewOffset ?? 0,
            Duration = duration,
            Watched = duration > 0 ? (int)Math.Clamp((double)(item.ViewOffset ?? 0) * 100 / duration, 0, 100) : 0,
            Transcoded = (int)Math.Clamp(item.Transcode?.Progress ?? 0, 0, 100),
            AddedAt = item.AddedAt ?? 0,
            State = !session ? string.Empty : item.Player!.State == "paused" ? "pause" : "play",
            SessionType = !session ? string.Empty : IsTranscoding(item) ? "Transcoding" : "Direct Playing",
            Stream = session ? Decision(item.Media?.PartDecision ?? item.Transcode?.VideoDecision) : string.Empty,
            Id = item.Player?.MachineIdentifier ?? string.Empty,
            Session = item.Session?.Id ?? string.Empty,
            Bandwidth = item.Session?.Bandwidth ?? 0,
            BandwidthType = item.Session?.Location ?? string.Empty,
            User = view.ShowUser ? TautulliNames.Apply(view.Names, item.User?.Title ?? string.Empty) : string.Empty,
            UserThumb = view.ShowUser ? item.User?.Thumb ?? string.Empty : string.Empty,
            UserAddress = view.ShowAddress && session ? item.Player!.Address ?? string.Empty : HiddenAddress,
            Address = ratingKey.Length == 0 ? string.Empty
                : $"{(tab is not null ? tab + "web/index.html" : "https://app.plex.tv/desktop/")}#!/server/{Uri.EscapeDataString(view.MachineId)}/details?key=/library/metadata/{ratingKey}",
            OpenTab = tab is not null && view.Settings.TabName.Length > 0,
            TabName = tab is not null ? view.Settings.TabName : string.Empty,
            UserStream = session ? UserStream(item) : null,
            Metadata = new PlexItemMetadata
            {
                ItemGuid = item.ItemGuid ?? string.Empty,
                Summary = item.Summary ?? string.Empty,
                Rating = item.Rating?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Duration = duration,
                OriginallyAvailableAt = item.OriginallyAvailableAt ?? string.Empty,
                Year = item.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Studio = item.Studio ?? string.Empty,
                Tagline = item.Tagline ?? string.Empty,
                Genres = item.Genres,
                Actors = [.. item.Roles.Select(role => new PlexActor(role.Name ?? string.Empty, role.Role ?? string.Empty, role.Thumb ?? string.Empty))],
            },
        };
    }

    /// <summary>
    /// A URL of HomePort's image proxy (relative, like Organizr's) for a Plex artwork path, or the placeholder when
    /// there's no usable path. The token is never part of it; the proxy adds it on the server.
    /// </summary>
    internal static string ImageUrl(string? path, string key, int height, int width) =>
        string.Create(CultureInfo.InvariantCulture,
            $"api/v2/homepage/image?source=plex&img={(PlexClient.IsImagePath(path) ? Uri.EscapeDataString(path!) : string.Empty)}&height={height}&width={width}&key={Uri.EscapeDataString(PlexClient.IsImagePath(path) ? key : "no-list")}");

    /// <summary>The portal tab's base URL when it's a usable http(s) URL.</summary>
    internal static string? TabBase(string? tabUrl) =>
        !string.IsNullOrWhiteSpace(tabUrl) && IntegrationServer.TryNormalize(tabUrl, out var uri) && tabUrl.Contains("://", StringComparison.Ordinal)
            ? uri.ToString()
            : null;

    /// <summary>Plex's decision words as Organizr shows them.</summary>
    internal static string Decision(string? decision) => decision switch
    {
        "transcode" => "Transcode",
        "copy" => "Direct Stream",
        _ => "Direct Play",
    };

    private static (string Title, string Secondary, string NowPlayingTitle, string NowPlayingBottom) Titles(PlexMetadata item)
    {
        var title = item.Title ?? string.Empty;
        var year = item.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        switch (item.Type)
        {
            case "episode":
                var show = item.GrandparentTitle ?? title;
                var number = string.Create(CultureInfo.InvariantCulture, $"S{item.ParentIndex ?? 0} · E{item.Index ?? 0}");
                return (show, number, $"{show} - {title}", number);
            case "season":
                return (item.ParentTitle ?? title, title, $"{item.ParentTitle} - {title}", year);
            case "track":
                var artist = item.GrandparentTitle ?? string.Empty;
                return (artist.Length > 0 ? artist : title, title, artist.Length > 0 ? $"{artist} - {title}" : title, item.ParentTitle ?? string.Empty);
            case "album":
                return (item.ParentTitle ?? title, title, $"{item.ParentTitle} - {title}", year);
            default:
                return (title, year, title, year);
        }
    }

    private static bool IsTranscoding(PlexMetadata item) =>
        item.Transcode?.VideoDecision == "transcode" || item.Transcode?.AudioDecision == "transcode" || item.Media?.PartDecision == "transcode";

    private static PlexUserStream UserStream(PlexMetadata item)
    {
        var transcode = item.Transcode;
        var media = item.Media;
        return new PlexUserStream(
            item.Player?.Platform ?? string.Empty,
            item.Player?.Product ?? string.Empty,
            item.Player?.Device ?? string.Empty,
            Decision(media?.PartDecision ?? transcode?.VideoDecision),
            media?.VideoResolution ?? string.Empty,
            transcode?.Throttled ?? false,
            transcode?.SourceVideoCodec ?? media?.VideoCodec ?? string.Empty,
            transcode?.VideoCodec ?? media?.VideoCodec ?? string.Empty,
            transcode?.AudioCodec ?? media?.AudioCodec ?? string.Empty,
            transcode?.SourceAudioCodec ?? media?.AudioCodec ?? string.Empty,
            Decision(transcode?.VideoDecision),
            Decision(transcode?.AudioDecision),
            transcode?.Container ?? media?.Container ?? string.Empty,
            (transcode?.AudioChannels ?? media?.AudioChannels)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static string Nonce() => RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString(CultureInfo.InvariantCulture);
}
