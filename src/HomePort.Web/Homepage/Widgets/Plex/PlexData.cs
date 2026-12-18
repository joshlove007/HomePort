using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;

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

    /// <summary>User names and avatars: either "show names" setting, each with its own group.</summary>
    public static bool ShowUser(PlexSettings settings, int callerGroupId) =>
        ShowAddress(settings, callerGroupId) ||
        (settings.ShowStreamNamesWithoutIp && GroupLevels.Allows(callerGroupId, settings.ShowStreamNamesWithoutIpGroupId));

    /// <summary>Player IP addresses: only the "show names" setting that includes them.</summary>
    public static bool ShowAddress(PlexSettings settings, int callerGroupId) =>
        settings.ShowStreamNames && GroupLevels.Allows(callerGroupId, settings.ShowStreamNamesGroupId);
}

/// <summary>A configured Plex server ready to call: its settings, client, token and machine id.</summary>
internal sealed record PlexSource(PlexSettings Settings, PlexClient Client, string Token, string MachineId)
{
    public const string ClientName = "plex";

    public const int MaxSessions = 100;

    public const int MaxRecentPerType = 100;

    public const int MaxPlaylists = 20;

    public const int MaxPlaylistItems = 50;

    /// <summary>
    /// Opens the configured server. Throws <see cref="HttpRequestException"/> when it isn't usable (no URL, or the
    /// token can't be read), which the routes answer like an unreachable server.
    /// </summary>
    public static async Task<PlexSource> OpenAsync(IServiceProvider services, PlexSettings settings, int refreshMs, CancellationToken cancellationToken)
    {
        var secrets = services.GetRequiredService<SecretStore>();
        var server = IntegrationServer.Create(settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate,
            refreshMs >= 1000 ? TimeSpan.FromMilliseconds(refreshMs) : null);
        if (server is null || await secrets.GetAsync(PlexSettings.TokenSecret, cancellationToken) is not { Length: > 0 } token)
        {
            throw new HttpRequestException("Plex isn't set up.");
        }

        var machineId = await secrets.GetAsync(PlexSettings.MachineIdSecret, cancellationToken) ?? string.Empty;
        return new PlexSource(settings, services.GetRequiredService<IntegrationClients>().Create<PlexClient>(ClientName, server), token, machineId);
    }

    public PlexView ViewFor(int callerGroupId, TimeProvider time) =>
        new(Settings, MachineId, PlexAccess.ShowUser(Settings, callerGroupId), PlexAccess.ShowAddress(Settings, callerGroupId), time.GetUtcNow().ToUnixTimeSeconds());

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
        var playlists = (await Client.GetPlaylistsAsync(Token, cancellationToken))
            .Where(playlist => playlist.PlaylistType is null or "video" && playlist.Key is not null &&
                               !(playlist.Title ?? string.Empty).Contains("private", StringComparison.OrdinalIgnoreCase))
            .Take(MaxPlaylists)
            .ToList();
        var result = new List<(string, IReadOnlyList<PlexItem>)>();
        foreach (var playlist in playlists)
        {
            var items = await Client.GetPlaylistItemsAsync(Token, playlist.Key!, MaxPlaylistItems, cancellationToken);
            result.Add((playlist.Title ?? string.Empty, [.. items.Take(MaxPlaylistItems).Select(item => PlexItems.From(item, view))]));
        }

        return result;
    }

    /// <summary>One item's details; empty when Plex doesn't know it or it's in a library excluded from now playing or recently added.</summary>
    public async Task<IReadOnlyList<PlexItem>> MetadataAsync(string ratingKey, PlexView view, CancellationToken cancellationToken)
    {
        if (await Client.GetMetadataAsync(Token, ratingKey, cancellationToken) is not { } item)
        {
            return [];
        }

        var excluded = PlexSettings.SectionIds(Settings.StreamsExclude).Union(PlexSettings.SectionIds(Settings.RecentExclude));
        return item.LibrarySectionId is { } section && excluded.Contains(section, StringComparer.Ordinal) ? [] : [PlexItems.From(item, view)];
    }
}
