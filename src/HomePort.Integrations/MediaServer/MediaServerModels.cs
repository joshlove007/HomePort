namespace HomePort.Integrations.MediaServer;

/// <summary>Jellyfin started as a fork of Emby, so both speak the same REST API with a few differences in paths and auth.</summary>
public enum MediaServerKind
{
    Jellyfin,
    Emby,
}

/// <summary>Which server dialect to speak and the API key to send. The key is a credential: never log it.</summary>
public sealed record MediaServerAuth(MediaServerKind Kind, string ApiKey)
{
    public override string ToString() => $"MediaServerAuth {{ Kind = {Kind} }}";
}

public sealed record MediaServerSystemInfo(string? ServerName, string? Version, string? Id);

public sealed record MediaServerUser(string? Id, string? Name, MediaServerUserPolicy? Policy);

public sealed record MediaServerUserPolicy(bool IsAdministrator, bool IsDisabled);

/// <summary>A playback session (<c>GET /Sessions</c>); only the fields the homepage shows.</summary>
public sealed record MediaServerSession(
    string? Id,
    string? UserName,
    string? Client,
    string? DeviceName,
    string? DeviceId,
    string? RemoteEndPoint,
    MediaServerItem? NowPlayingItem,
    MediaServerPlayState? PlayState,
    MediaServerTranscoding? TranscodingInfo);

public sealed record MediaServerPlayState(long? PositionTicks, bool IsPaused, string? PlayMethod);

public sealed record MediaServerTranscoding(
    string? VideoCodec,
    string? AudioCodec,
    string? Container,
    bool? IsVideoDirect,
    bool? IsAudioDirect,
    long? Bitrate,
    double? CompletionPercentage,
    int? AudioChannels);

/// <summary>A library item (<c>BaseItemDto</c>); only the fields the homepage shows. Ticks are 100 ns.</summary>
public sealed record MediaServerItem
{
    public string? Id { get; init; }

    public string? ServerId { get; init; }

    public string? Name { get; init; }

    /// <summary><c>Movie</c>, <c>Episode</c>, <c>Season</c>, <c>Series</c>, <c>Audio</c>, <c>MusicAlbum</c>, ...</summary>
    public string? Type { get; init; }

    public string? SeriesName { get; init; }

    public string? SeriesId { get; init; }

    public int? ParentIndexNumber { get; init; }

    public int? IndexNumber { get; init; }

    public int? ProductionYear { get; init; }

    public string? Overview { get; init; }

    public double? CommunityRating { get; init; }

    public long? RunTimeTicks { get; init; }

    public string? PremiereDate { get; init; }

    public string? DateCreated { get; init; }

    public string? Container { get; init; }

    /// <summary>Set for live TV channels and programs (and channel plugins), which aren't library items.</summary>
    public string? ChannelId { get; init; }

    /// <summary><c>Video</c>, <c>Audio</c>, ...</summary>
    public string? MediaType { get; init; }

    public string? Album { get; init; }

    public string? AlbumId { get; init; }

    public string? AlbumArtist { get; init; }

    public IReadOnlyList<string>? Artists { get; init; }

    public IReadOnlyList<string>? Genres { get; init; }

    public IReadOnlyList<string>? Taglines { get; init; }

    public IReadOnlyList<MediaServerNamed>? Studios { get; init; }

    public IReadOnlyList<MediaServerPerson>? People { get; init; }

    public IReadOnlyDictionary<string, string>? ImageTags { get; init; }

    public IReadOnlyList<string>? BackdropImageTags { get; init; }

    public string? ParentBackdropItemId { get; init; }

    public IReadOnlyList<string>? ParentBackdropImageTags { get; init; }

    public IReadOnlyList<MediaServerTrack>? MediaStreams { get; init; }
}

public sealed record MediaServerNamed(string? Name);

public sealed record MediaServerPerson(string? Name, string? Role, string? Type);

/// <summary>One stream of a file: <c>Type</c> is <c>Video</c>, <c>Audio</c> or <c>Subtitle</c>.</summary>
public sealed record MediaServerTrack(string? Type, string? Codec, int? Height, int? Channels);
