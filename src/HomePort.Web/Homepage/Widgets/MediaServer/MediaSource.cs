using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.MediaServer;
using HomePort.Integrations.Plex;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>A configured Jellyfin or Emby server ready to call: its settings, the settings shared with Plex, its client and key.</summary>
internal sealed record MediaSource(
    MediaServerApp App,
    MediaServerWidgetSettings Settings,
    MediaConnection Connection,
    PlexSettings Shared,
    MediaServerClient Client,
    MediaServerAuth Auth,
    MediaLibraryAccess Library)
{
    public const int MaxSessions = 100;

    public const int MaxRecentPerType = 100;

    /// <summary>Recently added asks for these types: movies, episodes (the server groups them by show) and albums.</summary>
    private static readonly string[] RecentTypes = ["Movie", "Episode", "MusicAlbum"];

    /// <summary>
    /// Opens the server <paramref name="saved"/> describes. Throws <see cref="HttpRequestException"/> when it isn't
    /// usable (no URL or no key), which the routes answer like an unreachable server. Requests get the shared fixed timeout.
    /// </summary>
    public static MediaSource Open(MediaServerApp app, IServiceProvider services, MediaSaved saved) =>
        Open(app, services, saved.Settings, saved.Connection, saved.Shared);

    public static MediaSource Open(
        MediaServerApp app, IServiceProvider services, MediaServerWidgetSettings settings, MediaConnection connection, PlexSettings shared, TimeSpan? timeout = null)
    {
        if (connection.BaseUri is not { } baseUri || string.IsNullOrEmpty(connection.ApiKey) ||
            IntegrationServer.Create(baseUri.AbsoluteUri, connection.DisableCertCheck, connection.UseCustomCertificate, timeout) is not { } server)
        {
            throw new HttpRequestException($"{app.Title} isn't set up.");
        }

        var tls = app.TlsFor(server, services.GetRequiredService<CustomCertificateAuthority>().IsAvailable);
        var http = services.GetRequiredService<IntegrationClients>().CreateHttpClient(app.Type, server, tls);
        http.BaseAddress = baseUri;
        return new MediaSource(app, settings, connection, shared, new MediaServerClient(http), new MediaServerAuth(app.Kind, connection.ApiKey),
            services.GetRequiredService<MediaLibraryAccess>());
    }

    public MediaView ViewFor(int callerGroupId) => MediaAccess.ViewFor(App, Settings, Shared, Connection, callerGroupId);

    /// <summary>What's playing now: library items the library account can see, never live TV.</summary>
    public async Task<IReadOnlyList<MediaItem>> StreamsAsync(MediaView view, CancellationToken cancellationToken)
    {
        var sessions = (await Client.GetSessionsAsync(Auth, cancellationToken))
            .Where(session => session?.NowPlayingItem is { } item && MediaServerClient.IsItemId(item.Id) && !IsLiveTv(item))
            .Take(MaxSessions)
            .ToList();
        if (sessions.Count == 0)
        {
            return [];
        }

        var userId = await Library.UserIdAsync(this, cancellationToken);
        var visible = await Library.VisibleAsync(this, userId, [.. sessions.Select(session => session.NowPlayingItem!.Id!)], cancellationToken);
        return [.. sessions.Where(session => visible.Contains(session.NowPlayingItem!.Id!)).Select(session => MediaItems.From(session, view))];
    }

    /// <summary>
    /// Live TV channels and programs (and channel plugins' items, which carry a channel id too) aren't library items, so
    /// they're never shown, whatever their ids look like.
    /// </summary>
    internal static bool IsLiveTv(MediaServerItem item) =>
        item.Type is "TvChannel" or "LiveTvChannel" or "LiveTvProgram" or "Program" or "Channel" || !string.IsNullOrEmpty(item.ChannelId);

    /// <summary>
    /// The library account's newest movies, shows and albums. Each type's list keeps the server's order: grouped
    /// episodes come as their show, whose own date is when the show was added, not its newest episode. So an item sorts
    /// by the newest date among it and the items after it in its list, which merges the lists without reordering any.
    /// </summary>
    public async Task<IReadOnlyList<MediaItem>> RecentAsync(MediaView view, CancellationToken cancellationToken)
    {
        var userId = await Library.UserIdAsync(this, cancellationToken);
        var limit = Math.Clamp(Shared.RecentLimit, 1, MaxRecentPerType);
        var lists = await Task.WhenAll(RecentTypes.Select(type => Client.GetLatestAsync(Auth, userId, type, limit, cancellationToken)));
        return [.. lists
            .SelectMany(list =>
            {
                var items = list.Take(limit).Where(item => item is not null && MediaServerClient.IsItemId(item.Id)).Select(item => MediaItems.From(item, view)).ToList();
                var keys = new long[items.Count];
                var newest = long.MinValue;
                for (var i = items.Count - 1; i >= 0; i--)
                {
                    keys[i] = newest = Math.Max(newest, items[i].AddedAt);
                }

                return items.Select((item, i) => (Item: item, Key: keys[i]));
            })
            .OrderByDescending(entry => entry.Key)
            .Select(entry => entry.Item)];
    }

    /// <summary>
    /// One item's details; empty when the library account can't see it. Visibility is checked first: the per-user item
    /// route of Emby and Jellyfin 10.8 returns any item, whatever the user's library access, parental rating or blocked tags.
    /// </summary>
    public async Task<IReadOnlyList<MediaItem>> MetadataAsync(string itemId, MediaView view, CancellationToken cancellationToken)
    {
        var userId = await Library.UserIdAsync(this, cancellationToken);
        if (!(await Library.VisibleAsync(this, userId, [itemId], cancellationToken)).Contains(itemId))
        {
            return [];
        }

        // Jellyfin takes a GUID in any spelling and answers in its own.
        return await Client.GetItemAsync(Auth, userId, itemId, cancellationToken) is { Id: { } id } item &&
               MediaServerClient.SameItem(id) == MediaServerClient.SameItem(itemId)
            ? [MediaItems.From(item, view)]
            : [];
    }

    /// <summary>Whether artwork of <paramref name="itemId"/> may be shown: the library account can see the item.</summary>
    public async Task<bool> ShowsAsync(string itemId, CancellationToken cancellationToken)
    {
        var userId = await Library.UserIdAsync(this, cancellationToken);
        return (await Library.VisibleAsync(this, userId, [itemId], cancellationToken)).Contains(itemId);
    }
}
