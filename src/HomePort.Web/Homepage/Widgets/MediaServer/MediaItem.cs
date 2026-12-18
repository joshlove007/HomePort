using System.Text.Json.Serialization;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// One Jellyfin or Emby item as the homepage shows it, in the same shape as the Plex widget's items (Organizr's
/// homepage item, docs/spec/api/homepage.md), so the card and the compat routes share one format. Built by
/// <see cref="MediaItems"/>. Never holds the API key: images are URLs of HomePort's own gated image proxy.
/// </summary>
internal sealed record MediaItem
{
    /// <summary><c>movie</c>, <c>tv</c>, <c>music</c> or <c>clip</c>.</summary>
    public string Type { get; init; } = "clip";

    /// <summary>The server's own type (<c>Movie</c>, <c>Episode</c>, <c>Season</c>, <c>Series</c>, <c>Audio</c>, <c>MusicAlbum</c>...).</summary>
    public string OriginalType { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string SecondaryTitle { get; init; } = string.Empty;

    public string Summary { get; init; } = string.Empty;

    public string NowPlayingTitle { get; init; } = string.Empty;

    public string NowPlayingBottom { get; init; } = string.Empty;

    /// <summary>The item id; <see cref="MetadataKey"/> is what the metadata route takes.</summary>
    public string RatingKey { get; init; } = string.Empty;

    public string MetadataKey { get; init; } = string.Empty;

    public string Uid { get; init; } = string.Empty;

    /// <summary>The id of the item whose poster is shown (an episode shows its series').</summary>
    public string Thumb { get; init; } = string.Empty;

    public string NowPlayingThumb { get; init; } = string.Empty;

    public string Key { get; init; } = string.Empty;

    public string NowPlayingKey { get; init; } = string.Empty;

    public string ImageURL { get; init; } = string.Empty;

    public string NowPlayingImageURL { get; init; } = string.Empty;

    public string OriginalImage { get; init; } = string.Empty;

    public string NowPlayingOriginalImage { get; init; } = string.Empty;

    /// <summary>Milliseconds.</summary>
    public long Elapsed { get; init; }

    public long Duration { get; init; }

    /// <summary>Percent watched.</summary>
    public int Watched { get; init; }

    /// <summary>Percent the transcoder is at.</summary>
    public int Transcoded { get; init; }

    /// <summary>Unix seconds.</summary>
    public long AddedAt { get; init; }

    /// <summary><c>play</c> or <c>pause</c> for a session, empty otherwise.</summary>
    public string State { get; init; } = string.Empty;

    /// <summary><c>Transcoding</c> or <c>Direct Playing</c>.</summary>
    public string SessionType { get; init; } = string.Empty;

    /// <summary><c>Transcode</c>, <c>Direct Stream</c> or <c>Direct Play</c>.</summary>
    public string Stream { get; init; } = string.Empty;

    /// <summary>The player's device id.</summary>
    public string Id { get; init; } = string.Empty;

    public string Session { get; init; } = string.Empty;

    /// <summary>The transcode's bit rate in kbit/s, 0 when not transcoding.</summary>
    public long Bandwidth { get; init; }

    public string BandwidthType { get; init; } = string.Empty;

    /// <summary>Empty unless the caller may see who is watching.</summary>
    public string User { get; init; } = string.Empty;

    public string UserThumb { get; init; } = string.Empty;

    /// <summary>The player's address when the caller may see it, else <c>x.x.x.x</c>.</summary>
    public string UserAddress { get; init; } = MediaItems.HiddenAddress;

    /// <summary>Opens the item in the app's web client.</summary>
    public string Address { get; init; } = string.Empty;

    public bool OpenTab { get; init; }

    public string TabName { get; init; } = string.Empty;

    public MediaUserStream? UserStream { get; init; }

    public MediaItemMetadata Metadata { get; init; } = new();
}

internal sealed record MediaUserStream(
    string Platform, string Product, string Device, string Stream, string VideoResolution, bool Throttled, string SourceVideoCodec, string VideoCodec,
    string AudioCodec, string SourceAudioCodec, string VideoDecision, string AudioDecision, string Container, string AudioChannels);

internal sealed record MediaItemMetadata
{
    [JsonPropertyName("guid")]
    public string ItemGuid { get; init; } = string.Empty;

    public string Summary { get; init; } = string.Empty;

    public string Rating { get; init; } = string.Empty;

    public long Duration { get; init; }

    public string OriginallyAvailableAt { get; init; } = string.Empty;

    public string Year { get; init; } = string.Empty;

    public string Studio { get; init; } = string.Empty;

    public string Tagline { get; init; } = string.Empty;

    public IReadOnlyList<string> Genres { get; init; } = [];

    public IReadOnlyList<MediaActor> Actors { get; init; } = [];
}

internal sealed record MediaActor(string Name, string Role, string Thumb);
