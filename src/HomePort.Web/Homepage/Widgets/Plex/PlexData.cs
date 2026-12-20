using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;
using HomePort.Web.Homepage.Widgets.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>The Plex card's blocks, each with its own switch and group.</summary>
internal enum PlexBlock
{
    Streams,
    Recent,
    Playlists,
}

/// <summary>Who may see which block, and whose names and addresses (docs/spec/homepage.md, Plex).</summary>
internal static class PlexAccess
{
    public static HomepageGateRule Rule(PlexSettings settings, PlexBlock block) => block switch
    {
        PlexBlock.Streams => new("homepagePlexStreams", settings.Streams, settings.StreamsGroupId),
        PlexBlock.Recent => new("homepagePlexRecent", settings.Recent, settings.RecentGroupId),
        _ => new("homepagePlexPlaylist", settings.Playlist, settings.PlaylistGroupId),
    };

    public static bool Allows(PlexSettings settings, PlexBlock block, int callerGroupId) =>
        Rule(settings, block) is { Enabled: true } rule && GroupLevels.Allows(callerGroupId, rule.GroupId);

    /// <summary>True when the caller may see at least one block (artwork is only for them).</summary>
    public static bool AllowsAny(PlexSettings settings, int callerGroupId) =>
        Enum.GetValues<PlexBlock>().Any(block => Allows(settings, block, callerGroupId));

    /// <summary>Library section ids excluded from now playing or recently added; their items are hidden everywhere else too.</summary>
    public static IReadOnlySet<string> ExcludedSections(PlexSettings settings) =>
        PlexSettings.SectionIds(settings.StreamsExclude).Union(PlexSettings.SectionIds(settings.RecentExclude)).ToHashSet(StringComparer.Ordinal);

    /// <summary>User names and avatars: either "show names" setting, each with its own group.</summary>
    public static bool ShowUser(PlexSettings settings, int callerGroupId) =>
        ShowAddress(settings, callerGroupId) ||
        (settings.ShowStreamNamesWithoutIp && GroupLevels.Allows(callerGroupId, settings.ShowStreamNamesWithoutIpGroupId));

    /// <summary>Player IP addresses: only the "show names" setting that includes them.</summary>
    public static bool ShowAddress(PlexSettings settings, int callerGroupId) =>
        settings.ShowStreamNames && GroupLevels.Allows(callerGroupId, settings.ShowStreamNamesGroupId);
}

/// <summary>The saved Plex settings, token and machine id, read together (<see cref="PlexSource.ReadSavedAsync(IServiceProvider, CancellationToken)"/>).</summary>
internal sealed record PlexSaved(PlexSettings Settings, string? Token, string? MachineId);

/// <summary>A configured Plex server ready to call: its settings, client, token and machine id.</summary>
internal sealed record PlexSource(PlexSettings Settings, PlexClient Client, string Token, string MachineId)
{
    public const string ClientName = "plex";

    public const int MaxSessions = 100;

    public const int MaxRecentPerType = 100;

    public const int MaxPlaylists = 20;

    public const int MaxPlaylistItems = 50;

    public const int MaxSearchResults = 50;

    /// <summary>The saved settings, token and machine id, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<PlexSaved> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var secrets = services.GetRequiredService<SecretStore>();
            return new PlexSaved(
                await services.GetRequiredService<SettingsStore>().GetAsync<PlexSettings>(PlexSettings.Section, cancellationToken),
                await secrets.GetAsync(PlexSettings.TokenSecret, cancellationToken),
                await secrets.GetAsync(PlexSettings.MachineIdSecret, cancellationToken));
        }, cancellationToken);

    /// <summary>
    /// The request's snapshot (<see cref="HomepageWidgetContext.SnapshotAsync"/>): the block rules the gate checked, the
    /// server and the token every route then uses all come from this one read.
    /// </summary>
    public static Task<PlexSaved> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>
    /// Opens the server <paramref name="saved"/> describes. Throws <see cref="HttpRequestException"/> when it isn't usable
    /// (no URL, or the token can't be read), which the routes answer like an unreachable server. Requests get the shared
    /// fixed timeout, not one derived from a block's refresh interval.
    /// </summary>
    public static PlexSource Open(IServiceProvider services, PlexSaved saved)
    {
        var settings = saved.Settings;
        var server = IntegrationServer.Create(settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate);
        if (server is null || saved.Token is not { Length: > 0 } token)
        {
            throw new HttpRequestException("Plex isn't set up.");
        }

        return new PlexSource(settings, services.GetRequiredService<IntegrationClients>().Create<PlexClient>(ClientName, server), token, saved.MachineId ?? string.Empty);
    }

    public PlexView ViewFor(int callerGroupId, TimeProvider time) =>
        new(Settings, MachineId, PlexAccess.ShowUser(Settings, callerGroupId), PlexAccess.ShowAddress(Settings, callerGroupId), time.GetUtcNow().ToUnixTimeSeconds());

    /// <summary>
    /// <see cref="ViewFor"/> with Tautulli's friendly names for now playing's users, when <paramref name="withNames"/>, the
    /// caller may see names at all and <see cref="PlexSettings.UseCustomStreamNames"/> is on.
    /// </summary>
    public async Task<PlexView> ViewForAsync(IServiceProvider services, int callerGroupId, bool withNames, CancellationToken cancellationToken)
    {
        var view = ViewFor(callerGroupId, services.GetRequiredService<TimeProvider>());
        return withNames && view.ShowUser && Settings.UseCustomStreamNames
            ? view with { Names = await TautulliNames.ForPlexAsync(services, cancellationToken) }
            : view;
    }

    /// <summary>Now playing, without sessions from excluded libraries or from no library at all.</summary>
    public async Task<IReadOnlyList<PlexItem>> StreamsAsync(PlexView view, CancellationToken cancellationToken)
    {
        var excluded = PlexSettings.SectionIds(Settings.StreamsExclude);
        var sessions = await Client.GetSessionsAsync(Token, cancellationToken);
        return [.. sessions
            .Where(session => session.LibrarySectionId is { Length: > 0 } section && !excluded.Contains(section))
            .Take(MaxSessions)
            .Select(session => PlexItems.From(session, view))];
    }

    /// <summary>Recently added movies, TV and music, newest first, without excluded libraries.</summary>
    public async Task<IReadOnlyList<PlexItem>> RecentAsync(PlexView view, CancellationToken cancellationToken)
    {
        var excluded = PlexSettings.SectionIds(Settings.RecentExclude);
        var limit = Math.Clamp(Settings.RecentLimit, 1, MaxRecentPerType);
        var lists = await Task.WhenAll(
            Client.GetRecentlyAddedAsync(Token, PlexClient.MovieType, limit, cancellationToken),
            Client.GetRecentlyAddedAsync(Token, PlexClient.ShowType, limit, cancellationToken),
            Client.GetRecentlyAddedAsync(Token, PlexClient.ArtistType, limit, cancellationToken));
        return [.. lists
            .SelectMany(list => list.Take(limit))
            .Where(item => item.LibrarySectionId is not { } section || !excluded.Contains(section))
            .OrderByDescending(item => item.AddedAt ?? 0)
            .Select(item => PlexItems.From(item, view))];
    }

    /// <summary>Video playlists without "private" in the title, each with its first items.</summary>
    public async Task<IReadOnlyList<(string Title, IReadOnlyList<PlexItem> Items)>> PlaylistsAsync(PlexView view, CancellationToken cancellationToken)
    {
        var playlists = Visible(await Client.GetPlaylistsAsync(Token, cancellationToken));
        var result = new List<(string, IReadOnlyList<PlexItem>)>();
        foreach (var playlist in playlists)
        {
            var items = await Client.GetPlaylistItemsAsync(Token, playlist.Key!, MaxPlaylistItems, cancellationToken);
            result.Add((playlist.Title ?? string.Empty, [.. items.Take(MaxPlaylistItems).Select(item => PlexItems.From(item, view))]));
        }

        return result;
    }

    /// <summary>The rating keys of the playlists the card shows (see <see cref="PlaylistsAsync"/>).</summary>
    public async Task<IReadOnlySet<string>> VisiblePlaylistIdsAsync(CancellationToken cancellationToken) =>
        Visible(await Client.GetPlaylistsAsync(Token, cancellationToken)).Select(playlist => playlist.RatingKey).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>Video playlists without "private" in the title, at most <see cref="MaxPlaylists"/>.</summary>
    private static List<PlexMetadata> Visible(IEnumerable<PlexMetadata> playlists) =>
        [.. playlists
            .Where(playlist => playlist.PlaylistType is null or "video" && playlist.Key is not null &&
                               !(playlist.Title ?? string.Empty).Contains("private", StringComparison.OrdinalIgnoreCase))
            .Take(MaxPlaylists)];

    /// <summary>One item's details; empty when Plex doesn't know it or it's in a library excluded from now playing or recently added.</summary>
    public async Task<IReadOnlyList<PlexItem>> MetadataAsync(string ratingKey, PlexView view, CancellationToken cancellationToken)
    {
        if (await Client.GetMetadataAsync(Token, ratingKey, cancellationToken) is not { } item)
        {
            return [];
        }

        return item.LibrarySectionId is { } section && PlexAccess.ExcludedSections(Settings).Contains(section) ? [] : [PlexItems.From(item, view)];
    }

    /// <summary>
    /// Library items matching <paramref name="query"/>, at most <see cref="MaxSearchResults"/>, without items from libraries
    /// excluded from now playing, recently added or search (<see cref="PlexSettings.SearchExclude"/>).
    /// </summary>
    public async Task<IReadOnlyList<PlexItem>> SearchAsync(string query, PlexView view, CancellationToken cancellationToken)
    {
        var excluded = PlexAccess.ExcludedSections(Settings).Union(PlexSettings.SectionIds(Settings.SearchExclude)).ToHashSet(StringComparer.Ordinal);
        var items = await Client.SearchAsync(Token, query, MaxSearchResults, cancellationToken);
        return [.. items
            .Where(item => item.LibrarySectionId is not { } section || !excluded.Contains(section))
            .Take(MaxSearchResults)
            .Select(item => PlexItems.From(item, view))];
    }
}
