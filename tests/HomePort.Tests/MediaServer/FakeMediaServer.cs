using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace HomePort.Tests.MediaServer;

/// <summary>
/// A stand-in Jellyfin or Emby server with synthetic content. Like the real ones it refuses calls without the API key
/// (Jellyfin in its <c>Authorization: MediaBrowser ... Token="..."</c> header, which 10.11 insists on; Emby in
/// <c>X-Emby-Token</c>). Items live in four libraries; "kid" can't open the home videos one. Per-user lists (latest
/// items, views) and ancestors only show the user's libraries, but as on the real servers an <c>Ids=</c> query and the
/// old per-user item route return any item, whatever the user can open. Jellyfin has the current
/// <c>/Items...?userId=</c> and <c>/UserViews</c> routes (and, with <see cref="LegacyOnly"/>, only the old
/// <c>/Users/&lt;id&gt;/...</c> ones, like 10.8, which answers 405 to <c>GET /Items/&lt;id&gt;</c>); Emby only has the
/// old ones. Two live TV sessions play items filed under the films library. "Kid" can't see the rated film (in the films
/// library) for its parental rating: like the real servers, per-user lists and queries (an <c>Ids=</c> one too) leave it
/// out, and Jellyfin 10.9+ refuses its ancestors and item, but Jellyfin 10.8 and Emby answer both. With
/// <see cref="Grouped"/>, kid's views group the films and shows libraries into made-up views, as Jellyfin's "group into
/// views" option does. Emby, as 4.10 does, ignores <c>IncludeItemTypes=MusicAlbum</c> on its latest route, names no
/// ancestors for a music album and leaves albums out of a recursive query unless they're asked for by type. Records
/// every request.
/// </summary>
internal sealed class FakeMediaServer(string kind, string basePath = "") : HttpMessageHandler
{
    public const string ApiKey = "synthetic-media-key-7c1e";

    public const string AdminId = "a0000000000000000000000000000001";
    public const string KidId = "b0000000000000000000000000000002";
    public const string DisabledAdminId = "c0000000000000000000000000000003";
    public const string ServerId = "f0000000000000000000000000000001";

    public const string SeriesId = "5e000000000000000000000000000001";
    public const string EpisodeId = "e0000000000000000000000000000001";
    public const string HiddenMovieId = "d0000000000000000000000000000001";
    public const string OlderMovieId = "d0000000000000000000000000000002";
    public const string NewMovieId = "d0000000000000000000000000000003";
    public const string RatedMovieId = "d0000000000000000000000000000004";
    public const string OtherEpisodeId = "e0000000000000000000000000000002";
    public const string AlbumId = "ab000000000000000000000000000001";
    public const string LiveChannelId = "7c000000000000000000000000000001";
    public const string LiveProgramId = "7c000000000000000000000000000002";

    public const string FilmsLibraryId = "11000000000000000000000000000001";
    public const string ShowsLibraryId = "11000000000000000000000000000002";
    public const string MusicLibraryId = "11000000000000000000000000000003";
    public const string HomeVideosLibraryId = "11000000000000000000000000000004";
    private const string RootFolderId = "10000000000000000000000000000000";
    private const string GroupedMoviesViewId = "9a000000000000000000000000000001";
    private const string GroupedShowsViewId = "9a000000000000000000000000000002";

    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6];

    public bool IsJellyfin => kind == "jellyfin";

    public ConcurrentQueue<(string PathAndQuery, string? Key)> Requests { get; } = new();

    public HttpStatusCode? FailWith { get; set; }

    /// <summary>Every answer is a 200 whose body breaks while it's read, as a corrupt gzip body does.</summary>
    public bool Junk { get; set; }

    /// <summary>Every answer sends its headers and then never sends the body.</summary>
    public bool Stall { get; set; }

    private int _stalledReadsCancelled;

    /// <summary>Reads of a stalled body (<see cref="Stall"/>) that the reader gave up on.</summary>
    public int StalledReadsCancelled => Volatile.Read(ref _stalledReadsCancelled);

    public bool Unreachable { get; set; }

    /// <summary>Jellyfin 10.8 and older: no <c>/Items...?userId=</c> routes.</summary>
    public bool LegacyOnly { get; set; }

    /// <summary>Kid's views show the films and shows libraries grouped, under made-up view ids.</summary>
    public bool Grouped { get; set; }

    /// <summary>One more session plays the rated film.</summary>
    public bool PlaysRated { get; set; }

    /// <summary>Kid can't open the music library.</summary>
    public bool KidWithoutMusic { get; set; }

    /// <summary>Kid can't see the album for its parental rating.</summary>
    public bool AlbumRated { get; set; }

    /// <summary>
    /// Latest episodes come grouped, as Jellyfin groups several new episodes of one show: the show first (it has the
    /// newest episode, but its own date is old), then another show's single newer episode.
    /// </summary>
    public bool GroupedLatest { get; set; }

    /// <summary>When set, every JSON answer has this body.</summary>
    public string? RawBody { get; set; }

    public int Count(string path) => Requests.Count(request => request.PathAndQuery.Split('?')[0] == basePath + path);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = KeyOf(request);
        var uri = request.RequestUri!;
        Requests.Enqueue((uri.PathAndQuery, key));
        if (Unreachable)
        {
            throw new HttpRequestException($"Connection refused ({uri})");
        }

        if (Junk)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) });
        }

        if (Stall)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(() => Interlocked.Increment(ref _stalledReadsCancelled))) });
        }

        if (FailWith is { } status)
        {
            return Task.FromResult(new HttpResponseMessage(status));
        }

        if (key != ApiKey)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }

        if (!uri.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var path = uri.AbsolutePath[basePath.Length..];
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (path.EndsWith("/Images/Primary", StringComparison.Ordinal) || path.EndsWith("/Images/Backdrop", StringComparison.Ordinal))
        {
            var id = Canonical(path.Split('/')[2]);
            return Task.FromResult(Items.ContainsKey(id) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) } : NotFound());
        }

        if (RawBody is not null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RawBody, Encoding.UTF8, "application/json") });
        }

        return Task.FromResult(Route(path, query) ?? NotFound());
    }

    private HttpResponseMessage? Route(string path, System.Collections.Specialized.NameValueCollection query)
    {
        var segments = path.Trim('/').Split('/');
        var modern = IsJellyfin && !LegacyOnly;
        switch (segments)
        {
            case ["System", "Info"]:
                return Json(new { ServerName = "Synthetic Server", Version = "10.10.0", Id = ServerId });
            case ["Users"]:
                return Json(new object[]
                {
                    new { Id = DisabledAdminId, Name = "retired-admin", Policy = new { IsAdministrator = true, IsDisabled = true } },
                    new { Id = KidId, Name = "Kid", Policy = new { IsAdministrator = false, IsDisabled = false } },
                    new { Id = AdminId, Name = "synthetic-admin", Policy = new { IsAdministrator = true, IsDisabled = false } },
                });
            case ["Sessions"]:
                return Json(Sessions());
            case ["UserViews"] when modern:
                return Views(query["userId"]);
            case ["Users", var user, "Views"] when !modern:
                return Views(user);
            case ["UserViews", "GroupingOptions"] when modern:
                return GroupingOptions(query["userId"]);
            case ["Users", var user, "GroupingOptions"] when !modern:
                return GroupingOptions(user);
            case ["Items", var id, "Ancestors"] when modern && Blocked(query["userId"], Canonical(id)):
                // Jellyfin 10.9+ looks the item up as the user first.
                return null;
            case ["Items", var id, "Ancestors"]:
                return Ancestors(query["userId"] ?? query["UserId"], Canonical(id), IsJellyfin && LegacyOnly);
            case ["Items", "Latest"] when modern:
                return Latest(query["userId"], query);
            case ["Items"] when modern:
                return Visible(query["userId"], query, Canonical);
            case ["Items", var id] when modern:
                return Item(query["userId"], Canonical(id));
            case ["Items", _] when IsJellyfin:
                // Jellyfin 10.8 only has DELETE on /Items/{id}, so GET /Items/Latest and /Items/{id} answer 405.
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            case ["Users", var user, "Items", "Latest"] when !modern:
                return Latest(user, query);
            case ["Users", var user, "Items"] when !modern:
                return Visible(user, query, Canonical);
            case ["Users", var user, "Items", var id] when !modern && user is AdminId or KidId:
                // Like the real one, the old per-user item route ignores the user's library access.
                return Item(AdminId, Canonical(id));
            default:
                return null;
        }
    }

    private bool Sees(string? user, string id) => LibrariesOf(user).Contains(Library.GetValueOrDefault(id, FilmsLibraryId)) && !Blocked(user, id);

    /// <summary>Hidden from kid by its parental rating, whatever the library.</summary>
    private bool Blocked(string? user, string id) => user == KidId && (id == RatedMovieId || (AlbumRated && id == AlbumId));

    private static readonly Dictionary<string, string> Library = new()
    {
        [SeriesId] = ShowsLibraryId, [EpisodeId] = ShowsLibraryId, [HiddenMovieId] = HomeVideosLibraryId, [OlderMovieId] = FilmsLibraryId,
        [NewMovieId] = FilmsLibraryId, [AlbumId] = MusicLibraryId, [LiveChannelId] = FilmsLibraryId, [LiveProgramId] = FilmsLibraryId,
        [RatedMovieId] = FilmsLibraryId,
    };

    private string[] LibrariesOf(string? user) => user switch
    {
        AdminId => [FilmsLibraryId, ShowsLibraryId, MusicLibraryId, HomeVideosLibraryId],
        KidId => KidWithoutMusic ? [FilmsLibraryId, ShowsLibraryId] : [FilmsLibraryId, ShowsLibraryId, MusicLibraryId],
        _ => [],
    };

    private HttpResponseMessage? Views(string? user)
    {
        if (user is not (AdminId or KidId))
        {
            return null;
        }

        var views = LibrariesOf(user).Select(id => (object)new { Id = id, Type = "CollectionFolder" }).ToList();
        if (Grouped && user == KidId)
        {
            views = [.. LibrariesOf(user).Where(id => id is not (FilmsLibraryId or ShowsLibraryId)).Select(id => (object)new { Id = id, Type = "CollectionFolder" }),
                new { Id = GroupedMoviesViewId, Type = "UserView", CollectionType = "movies" },
                new { Id = GroupedShowsViewId, Type = "UserView", CollectionType = "tvshows" }];
        }

        return Json(new { Items = views.ToArray() });
    }

    /// <summary>The libraries a user can open that can be grouped (films and shows; music and home videos can't).</summary>
    private HttpResponseMessage? GroupingOptions(string? user) =>
        user is AdminId or KidId
            ? Json(LibrariesOf(user).Where(id => id is FilmsLibraryId or ShowsLibraryId).Select(id => new { Name = id == FilmsLibraryId ? "Films" : "Shows", Id = id }).ToArray())
            : null;

    /// <summary>
    /// The folders above an item; its library only when the user can open it (as Jellyfin translates it per user).
    /// Jellyfin 10.8 fails with a 500 instead when the user can't open the library. Emby 4.x names none at all for a
    /// music album, which isn't a folder on disk there.
    /// </summary>
    private HttpResponseMessage? Ancestors(string? user, string id, bool jellyfin108)
    {
        if (!Library.TryGetValue(id, out var library))
        {
            return null;
        }

        if (!IsJellyfin && Items[id].Type == "MusicAlbum")
        {
            return Json(Array.Empty<object>());
        }

        if (jellyfin108 && !LibrariesOf(user).Contains(library))
        {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }

        var ancestors = new List<object>();
        if (id == EpisodeId)
        {
            ancestors.Add(new { Id = SeriesId, Type = "Series" });
        }

        if (LibrariesOf(user).Contains(library))
        {
            ancestors.Add(new { Id = library, Type = "CollectionFolder" });
        }

        ancestors.Add(new { Id = RootFolderId, Type = "AggregateFolder" });
        return Json(ancestors);
    }

    private HttpResponseMessage? Latest(string? user, System.Collections.Specialized.NameValueCollection query)
    {
        if (user is not (AdminId or KidId))
        {
            return null;
        }

        var limit = int.Parse(query["Limit"]!, System.Globalization.CultureInfo.InvariantCulture);
        var type = query["IncludeItemTypes"];
        if (GroupedLatest && type == "Episode")
        {
            return Json(new object[] { GroupedSeries, OtherEpisode }.Take(limit).ToArray());
        }

        // Newest first, as the real servers answer. Emby 4.x ignores MusicAlbum here (it answers every type) and groups
        // Audio into albums.
        Func<string, bool> asked = IsJellyfin ? itemType => itemType == type
            : type switch
            {
                "MusicAlbum" => _ => true,
                "Audio" => itemType => itemType == "MusicAlbum",
                _ => itemType => itemType == type,
            };
        return Json(Items.Values.Where(item => asked(item.Type) && Sees(user, item.Id))
            .OrderByDescending(item => JsonSerializer.SerializeToElement(item.Body).TryGetProperty("DateCreated", out var date) ? date.GetString() : string.Empty, StringComparer.Ordinal)
            .Take(limit).Select(item => item.Body).ToArray());
    }

    private static readonly object GroupedSeries = new
    {
        Id = SeriesId, ServerId, Name = "Example Show", Type = "Series", DateCreated = "2019-01-01T00:00:00Z", ImageTags = new { Primary = "p" },
    };

    private static readonly object OtherEpisode = new
    {
        Id = OtherEpisodeId, ServerId, Name = "Opener", Type = "Episode", SeriesName = "Other Show", ParentIndexNumber = 1, IndexNumber = 1,
        DateCreated = "2024-05-15T00:00:00Z", ImageTags = new { Primary = "p" },
    };

    /// <summary>Jellyfin takes a GUID in any spelling and answers with its own (dashless, lower case).</summary>
    private string Canonical(string id) => IsJellyfin && Guid.TryParse(id, out var guid) ? guid.ToString("N") : id;

    /// <summary>
    /// Like Jellyfin, a query by ids skips the user's library scope: every known item comes back, unless the query is
    /// rooted in a library (<c>ParentId</c> with <c>Recursive</c>). Either way the user's parental rating applies, and
    /// <c>IncludeItemTypes</c> limits the types. Emby 4.x leaves music albums out unless they're asked for by type.
    /// </summary>
    private HttpResponseMessage? Visible(string? user, System.Collections.Specialized.NameValueCollection query, Func<string, string> canonical)
    {
        var ids = (query["Ids"] ?? query["ids"] ?? string.Empty).Split(',').Select(canonical).ToArray();
        var parent = query["ParentId"] is { } parentId && query["Recursive"] == "true" ? canonical(parentId) : null;
        var types = query["IncludeItemTypes"]?.Split(',');
        bool Typed(string id) => types is null ? IsJellyfin || Items[id].Type != "MusicAlbum" : types.Contains(Items[id].Type);
        bool Found(string id) => Items.ContainsKey(id) && Typed(id) && !Blocked(user, id) && (parent is null || Library.GetValueOrDefault(id) == parent);
        return user is AdminId or KidId
            ? Json(new { Items = ids.Where(Found).Select(id => new { Id = id }).ToArray(), TotalRecordCount = ids.Length })
            : null;
    }

    private HttpResponseMessage? Item(string? user, string id) =>
        Items.TryGetValue(id, out var item) && Sees(user, id) ? Json(item.Body) : null;

    private static readonly Dictionary<string, (string Id, string Type, object Body)> Items = new[]
    {
        (SeriesId, "Series", (object)new { Id = SeriesId, ServerId, Name = "Example Show", Type = "Series", ImageTags = new { Primary = "p" }, BackdropImageTags = new[] { "b" } }),
        (EpisodeId, "Episode", new
        {
            Id = EpisodeId, ServerId, Name = "Pilot", Type = "Episode", SeriesName = "Example Show", SeriesId, ParentIndexNumber = 1, IndexNumber = 2,
            RunTimeTicks = 12_000_000_000L, DateCreated = "2024-05-01T00:00:00.0000000Z", ParentBackdropItemId = SeriesId, ParentBackdropImageTags = new[] { "b" },
            ImageTags = new { Primary = "p" },
        }),
        (HiddenMovieId, "Movie", new
        {
            Id = HiddenMovieId, ServerId, Name = "Hidden Home Video", Type = "Movie", ProductionYear = 2023, DateCreated = "2024-03-01T00:00:00Z",
            ImageTags = new { Primary = "p" },
        }),
        (OlderMovieId, "Movie", new
        {
            Id = OlderMovieId, ServerId, Name = "Older Film", Type = "Movie", ProductionYear = 1999, DateCreated = "2024-01-01T00:00:00Z", ImageTags = new { Primary = "p" },
        }),
        (NewMovieId, "Movie", new
        {
            Id = NewMovieId, ServerId, Name = "Brand New Film", Type = "Movie", ProductionYear = 2024, DateCreated = "2024-06-01T00:00:00Z",
            Overview = "A test.", CommunityRating = 7.5, PremiereDate = "2024-06-01T00:00:00.0000000Z", Taglines = new[] { "Only a test" },
            Genres = new[] { "Drama" }, Studios = new[] { new { Name = "Test Studio" } },
            People = new object[] { new { Name = "Ann Example", Role = "Lead", Type = "Actor" }, new { Name = "Dee Rector", Type = "Director" } },
            ImageTags = new { Primary = "p" }, BackdropImageTags = new[] { "b" },
        }),
        (RatedMovieId, "Movie", new
        {
            Id = RatedMovieId, ServerId, Name = "Rated Film", Type = "Movie", ProductionYear = 2020, DateCreated = "2023-01-01T00:00:00Z", ImageTags = new { Primary = "p" },
        }),
        (AlbumId, "MusicAlbum", new
        {
            Id = AlbumId, ServerId, Name = "Synthetic Album", Type = "MusicAlbum", AlbumArtist = "Test Band", ProductionYear = 2022,
            DateCreated = "2024-04-01T00:00:00Z", ImageTags = new { Primary = "p" },
        }),
    }.ToDictionary(item => item.Item1, item => (item.Item1, item.Item2, item.Item3));

    private object[] Sessions() =>
    [
        .. PlaysRated
            ? new object[]
            {
                new
                {
                    Id = "s6", UserName = "rated-viewer", Client = "TV app", DeviceName = "Box", DeviceId = "player-6", RemoteEndPoint = "10.7.7.7",
                    PlayState = new { PositionTicks = 0L, IsPaused = false, PlayMethod = "DirectPlay" },
                    NowPlayingItem = new { Id = RatedMovieId, ServerId, Name = "Rated Film", Type = "Movie", ImageTags = new { Primary = "p" } },
                },
            }
            : [],
        new
        {
            Id = "s1", UserName = "alice-viewer", Client = "Web Client", DeviceName = "TV", DeviceId = "player-1", RemoteEndPoint = "10.1.2.3",
            PlayState = new { PositionTicks = 6_000_000_000L, IsPaused = true, PlayMethod = "Transcode" },
            TranscodingInfo = new { VideoCodec = "h264", AudioCodec = "aac", Container = "ts", IsVideoDirect = false, IsAudioDirect = true, Bitrate = 8_000_000, CompletionPercentage = 75.5, AudioChannels = 2 },
            NowPlayingItem = new
            {
                Id = EpisodeId, ServerId, Name = "Pilot", Type = "Episode", SeriesName = "Example Show", SeriesId, ParentIndexNumber = 1, IndexNumber = 2,
                RunTimeTicks = 12_000_000_000L, ParentBackdropItemId = SeriesId, ParentBackdropImageTags = new[] { "b" },
                MediaStreams = new object[] { new { Type = "Video", Codec = "hevc", Height = 1080 }, new { Type = "Audio", Codec = "eac3", Channels = 6 } },
            },
        },
        new
        {
            Id = "s2", UserName = "bob-viewer", Client = "Android", DeviceName = "Phone", DeviceId = "player-2", RemoteEndPoint = "10.9.9.9",
            PlayState = new { PositionTicks = 0L, IsPaused = false, PlayMethod = "DirectPlay" },
            NowPlayingItem = new { Id = HiddenMovieId, ServerId, Name = "Hidden Home Video", Type = "Movie", ImageTags = new { Primary = "p" } },
        },
        new { Id = "s3", UserName = "idle-viewer", Client = "TV app", DeviceName = "Box", DeviceId = "player-3", RemoteEndPoint = "10.4.4.4" },
        new
        {
            Id = "s4", UserName = "live-viewer", Client = "TV app", DeviceName = "Box", DeviceId = "player-4", RemoteEndPoint = "10.5.5.5",
            PlayState = new { PositionTicks = 0L, IsPaused = false, PlayMethod = "Transcode" },
            NowPlayingItem = new { Id = LiveChannelId, ServerId, Name = "Channel 5", Type = "TvChannel", MediaType = "Video" },
        },
        new
        {
            Id = "s5", UserName = "program-viewer", Client = "TV app", DeviceName = "Box", DeviceId = "player-5", RemoteEndPoint = "10.6.6.6",
            PlayState = new { PositionTicks = 0L, IsPaused = false, PlayMethod = "DirectStream" },
            NowPlayingItem = new { Id = LiveProgramId, ServerId, Name = "Evening Film", Type = "Movie", ChannelId = LiveChannelId, ImageTags = new { Primary = "p" } },
        },
    ];

    private string? KeyOf(HttpRequestMessage request)
    {
        if (!IsJellyfin)
        {
            return request.Headers.TryGetValues("X-Emby-Token", out var tokens) ? tokens.Single() : null;
        }

        var header = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : string.Empty;
        const string marker = "Token=\"";
        var start = header.StartsWith("MediaBrowser ", StringComparison.Ordinal) ? header.IndexOf(marker, StringComparison.Ordinal) : -1;
        return start < 0 ? null : header[(start + marker.Length)..].TrimEnd('"');
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class BrokenStream : MemoryStream
    {
        public BrokenStream()
            : base([1, 2, 3])
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidDataException("corrupt gzip"));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new InvalidDataException("corrupt gzip"));
    }

    private sealed class StallingStream(Action cancelled) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled();
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
