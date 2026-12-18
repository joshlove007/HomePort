using System.Globalization;
using System.Security.Cryptography;
using HomePort.Integrations;
using HomePort.Integrations.MediaServer;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>Turns Jellyfin's and Emby's items and sessions into <see cref="MediaItem"/>s: titles per type, progress, links and image proxy URLs.</summary>
internal static class MediaItems
{
    public const string HiddenAddress = "x.x.x.x";

    private const long TicksPerMillisecond = 10_000;

    /// <summary>Organizr's display sizes (height x width), multiplied by the artwork size setting.</summary>
    private const int ListHeight = 300, ListWidth = 200, NowPlayingHeight = 675, NowPlayingWidth = 1200;

    private const int MaxGenres = 20, MaxActors = 20;

    /// <summary>A library item (recently added, details).</summary>
    public static MediaItem From(MediaServerItem item, MediaView view) => Build(item, null, view);

    /// <summary>A session's item, with who is watching where the caller may see it.</summary>
    public static MediaItem From(MediaServerSession session, MediaView view) => Build(session.NowPlayingItem!, session, view);

    private static MediaItem Build(MediaServerItem item, MediaServerSession? session, MediaView view)
    {
        var id = MediaServerClient.IsItemId(item.Id) ? item.Id! : string.Empty;
        var originalType = item.Type ?? string.Empty;
        var (title, secondary, nowPlayingTitle, nowPlayingBottom) = Titles(item);
        var poster = Poster(item);
        var (backdropId, backdropType) = Backdrop(item, poster);
        var listKey = poster is not null ? $"{poster}-list" : "no-list";
        var nowPlayingKey = backdropId is not null ? $"{backdropId}-np" : "no-np";
        var scale = view.ImageScale;
        var duration = Milliseconds(item.RunTimeTicks);
        var elapsed = Milliseconds(session?.PlayState?.PositionTicks);
        var tab = TabBase(view.Settings.TabUrl);

        return new MediaItem
        {
            Type = originalType switch
            {
                "Movie" => "movie",
                "Episode" or "Season" or "Series" => "tv",
                "Audio" or "MusicAlbum" or "MusicArtist" => "music",
                _ => "clip",
            },
            OriginalType = originalType,
            Title = title,
            SecondaryTitle = secondary,
            Summary = item.Overview ?? string.Empty,
            NowPlayingTitle = nowPlayingTitle,
            NowPlayingBottom = nowPlayingBottom,
            RatingKey = id,
            MetadataKey = id,
            Uid = id,
            Thumb = poster ?? string.Empty,
            NowPlayingThumb = backdropId ?? string.Empty,
            Key = listKey,
            NowPlayingKey = nowPlayingKey,
            ImageURL = ImageUrl(view.App, poster, "Primary", listKey, ListHeight * scale, ListWidth * scale),
            NowPlayingImageURL = ImageUrl(view.App, backdropId, backdropType, nowPlayingKey, NowPlayingHeight * scale, NowPlayingWidth * scale),
            OriginalImage = ImageUrl(view.App, poster, "Primary", $"{listKey}${Nonce()}", ListHeight * scale, ListWidth * scale),
            NowPlayingOriginalImage = ImageUrl(view.App, backdropId, backdropType, $"{nowPlayingKey}${Nonce()}", NowPlayingHeight * scale, NowPlayingWidth * scale),
            Elapsed = elapsed,
            Duration = duration,
            Watched = Percent(elapsed, duration),
            Transcoded = (int)Math.Clamp(session?.TranscodingInfo?.CompletionPercentage ?? 0, 0, 100),
            AddedAt = UnixSeconds(item.DateCreated),
            State = session is null ? string.Empty : session.PlayState?.IsPaused == true ? "pause" : "play",
            SessionType = session is null ? string.Empty : session.PlayState?.PlayMethod == "Transcode" ? "Transcoding" : "Direct Playing",
            Stream = session is null ? string.Empty : Decision(session.PlayState?.PlayMethod),
            Id = session?.DeviceId ?? string.Empty,
            Session = session?.Id ?? string.Empty,
            Bandwidth = Math.Max(session?.TranscodingInfo?.Bitrate ?? 0, 0) / 1000,
            User = view.ShowUser ? session?.UserName ?? string.Empty : string.Empty,
            UserAddress = view.ShowAddress && session is not null ? session.RemoteEndPoint ?? string.Empty : HiddenAddress,
            Address = id.Length == 0 ? string.Empty : Link(view, tab, id, item.ServerId),
            OpenTab = tab is not null && view.Settings.TabName.Trim().Length > 0,
            TabName = tab is not null ? view.Settings.TabName.Trim() : string.Empty,
            UserStream = session is null ? null : UserStream(session),
            Metadata = new MediaItemMetadata
            {
                Summary = item.Overview ?? string.Empty,
                Rating = item.CommunityRating?.ToString("0.#", CultureInfo.InvariantCulture) ?? string.Empty,
                Duration = duration,
                OriginallyAvailableAt = DateOnlyText(item.PremiereDate),
                Year = item.ProductionYear?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Studio = First(item.Studios)?.Name ?? string.Empty,
                Tagline = First(item.Taglines) ?? string.Empty,
                Genres = [.. (item.Genres ?? []).OfType<string>().Take(MaxGenres)],
                Actors = [.. (item.People ?? []).Where(person => person is { Type: "Actor" }).Take(MaxActors)
                    .Select(person => new MediaActor(person.Name ?? string.Empty, person.Role ?? string.Empty, string.Empty))],
            },
        };
    }

    /// <summary>
    /// A URL of HomePort's image proxy (relative, like Organizr's) for an item's artwork, or the placeholder when there's
    /// no usable id. The API key is never part of it; the proxy adds it on the server.
    /// </summary>
    internal static string ImageUrl(MediaServerApp app, string? itemId, string imageType, string key, int height, int width) =>
        MediaServerClient.IsItemId(itemId)
            ? string.Create(CultureInfo.InvariantCulture,
                $"api/v2/homepage/image?source={app.Type}&img={Uri.EscapeDataString(itemId!)}&height={height}&width={width}&key={Uri.EscapeDataString(key)}&type={imageType}")
            : string.Create(CultureInfo.InvariantCulture, $"api/v2/homepage/image?source={app.Type}&img=&height={height}&width={width}&key=no-list");

    /// <summary>A tab or link base URL when it's a usable http(s) URL, with a trailing slash.</summary>
    internal static Uri? TabBase(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.Contains("://", StringComparison.Ordinal) && IntegrationServer.TryNormalize(url, out var uri) ? uri : null;

    /// <summary>
    /// The admin's link template with <c>{id}</c> and <c>{serverId}</c> filled in, when it gives an http(s) URL;
    /// otherwise the app's web client at the tab URL or the address people use (Jellyfin), or app.emby.media (Emby).
    /// </summary>
    internal static string Link(MediaView view, Uri? tab, string id, string? serverId)
    {
        var server = MediaServerClient.IsItemId(serverId) ? serverId! : string.Empty;
        var template = view.Settings.Link.Trim();
        if (template.Length > 0)
        {
            var link = template.Replace("{id}", Uri.EscapeDataString(id), StringComparison.Ordinal)
                .Replace("{serverId}", Uri.EscapeDataString(server), StringComparison.Ordinal);
            if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return uri.AbsoluteUri;
            }
        }

        var query = $"id={Uri.EscapeDataString(id)}&serverId={Uri.EscapeDataString(server)}";
        var web = tab ?? view.BrowserBase;
        return view.App.Kind == MediaServerKind.Jellyfin
            ? web is null ? string.Empty : $"{web.AbsoluteUri}web/index.html#/details?{query}"
            : web is null ? $"https://app.emby.media/#!/item?{query}" : $"{web.AbsoluteUri}web/index.html#!/item?{query}";
    }

    /// <summary>The server's play methods as Organizr shows decisions.</summary>
    internal static string Decision(string? playMethod) => playMethod switch
    {
        "Transcode" => "Transcode",
        "DirectStream" => "Direct Stream",
        _ => "Direct Play",
    };

    private static (string Title, string Secondary, string NowPlayingTitle, string NowPlayingBottom) Titles(MediaServerItem item)
    {
        var name = item.Name ?? string.Empty;
        var year = item.ProductionYear?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        switch (item.Type)
        {
            case "Episode":
                var show = item.SeriesName ?? name;
                var number = string.Create(CultureInfo.InvariantCulture, $"S{item.ParentIndexNumber ?? 0} · E{item.IndexNumber ?? 0}");
                return (show, number, $"{show} - {name}", number);
            case "Season":
                return (item.SeriesName ?? name, name, $"{item.SeriesName} - {name}", year);
            case "Audio":
                var artist = item.AlbumArtist ?? First(item.Artists) ?? string.Empty;
                return (artist.Length > 0 ? artist : name, name, artist.Length > 0 ? $"{artist} - {name}" : name, item.Album ?? string.Empty);
            case "MusicAlbum":
                var albumArtist = item.AlbumArtist ?? string.Empty;
                return (albumArtist.Length > 0 ? albumArtist : name, name, albumArtist.Length > 0 ? $"{albumArtist} - {name}" : name, year);
            default:
                return (name, year, name, year);
        }
    }

    /// <summary>Whose poster an item shows: an episode its series', a track its album's, a season its own or its series'.</summary>
    private static string? Poster(MediaServerItem item)
    {
        var own = item.ImageTags?.ContainsKey("Primary") == true ? item.Id : null;
        var poster = item.Type switch
        {
            "Episode" => item.SeriesId ?? own,
            "Season" => own ?? item.SeriesId,
            "Audio" => item.AlbumId ?? own,
            _ => own,
        };
        return MediaServerClient.IsItemId(poster) ? poster : null;
    }

    /// <summary>The backdrop for now playing: the item's, else its parent's (an episode's series), else the poster.</summary>
    private static (string? Id, string Type) Backdrop(MediaServerItem item, string? poster)
    {
        if (item.BackdropImageTags is { Count: > 0 } && MediaServerClient.IsItemId(item.Id))
        {
            return (item.Id, "Backdrop");
        }

        if (item.ParentBackdropImageTags is { Count: > 0 } && MediaServerClient.IsItemId(item.ParentBackdropItemId))
        {
            return (item.ParentBackdropItemId, "Backdrop");
        }

        return (poster, "Primary");
    }

    private static MediaUserStream UserStream(MediaServerSession session)
    {
        var transcode = session.TranscodingInfo;
        var streams = session.NowPlayingItem?.MediaStreams ?? [];
        var video = streams.FirstOrDefault(stream => stream is { Type: "Video" });
        var audio = streams.FirstOrDefault(stream => stream is { Type: "Audio" });
        var method = session.PlayState?.PlayMethod;
        var direct = method == "DirectPlay" ? "Direct Play" : "Direct Stream";
        return new MediaUserStream(
            session.Client ?? string.Empty,
            session.Client ?? string.Empty,
            session.DeviceName ?? string.Empty,
            Decision(method),
            video?.Height is { } height and > 0 ? (height >= 2000 ? "4k" : height.ToString(CultureInfo.InvariantCulture)) : string.Empty,
            false,
            video?.Codec ?? string.Empty,
            transcode?.VideoCodec ?? video?.Codec ?? string.Empty,
            transcode?.AudioCodec ?? audio?.Codec ?? string.Empty,
            audio?.Codec ?? string.Empty,
            transcode?.IsVideoDirect == false ? "Transcode" : direct,
            transcode?.IsAudioDirect == false ? "Transcode" : direct,
            transcode?.Container ?? session.NowPlayingItem?.Container ?? string.Empty,
            (transcode?.AudioChannels ?? audio?.Channels)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static T? First<T>(IReadOnlyList<T>? list) => list is { Count: > 0 } ? list[0] : default;

    private static long Milliseconds(long? ticks) => Math.Max(ticks ?? 0, 0) / TicksPerMillisecond;

    private static int Percent(long part, long whole) => whole > 0 ? (int)Math.Clamp((double)part * 100 / whole, 0, 100) : 0;

    private static long UnixSeconds(string? date) =>
        DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? Math.Max(parsed.ToUnixTimeSeconds(), 0) : 0;

    private static string DateOnlyText(string? date) =>
        DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : string.Empty;

    private static string Nonce() => RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString(CultureInfo.InvariantCulture);
}
