using HomePort.Integrations;
using HomePort.Integrations.Plex;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>
/// Whether a caller may have a piece of Plex artwork. An artwork path names its item or playlist by id, so without
/// this anyone allowed one block could step through ids and see items from excluded libraries or private playlists.
/// An item's artwork is refused when the item is in an excluded library (or Plex doesn't know it); a playlist's
/// composite is served only when the caller may see playlists and the card shows that playlist. The lookups are
/// cached briefly in a size-limited cache: when it's full, new answers just aren't kept, nothing else is evicted.
/// Answers are kept per server (normalized URL and machine id), so a server replaced at the same URL never inherits
/// the old one's.
/// </summary>
internal sealed class PlexImageAccess : IDisposable
{
    public const int MaxEntries = 4096;

    public static readonly TimeSpan ItemLifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan PlaylistLifetime = TimeSpan.FromMinutes(1);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    public async Task<bool> AllowsAsync(PlexSource source, string path, int callerGroupId, CancellationToken cancellationToken)
    {
        var settings = source.Settings;
        var server = ServerKey(source);
        var (itemId, playlistId) = PlexClient.ImageOwner(path);
        if (playlistId is not null)
        {
            if (!PlexAccess.Allows(settings, PlexBlock.Playlists, callerGroupId))
            {
                return false;
            }

            var visible = await GetAsync($"playlists\n{server}", PlaylistLifetime, () => source.VisiblePlaylistIdsAsync(cancellationToken));
            return visible.Contains(playlistId);
        }

        if (itemId is null)
        {
            return false;
        }

        var excluded = PlexAccess.ExcludedSections(settings);
        if (excluded.Count == 0)
        {
            return true;
        }

        var item = await GetAsync($"item\n{server}\n{itemId}", ItemLifetime, async () =>
            await source.Client.GetMetadataAsync(source.Token, itemId, cancellationToken) is { } metadata
                ? new ItemSection(true, metadata.LibrarySectionId)
                : new ItemSection(false, null));
        return item.Found && (item.SectionId is null || !excluded.Contains(item.SectionId));
    }

    public void Dispose() => _cache.Dispose();

    private static string ServerKey(PlexSource source) =>
        $"{(IntegrationServer.TryNormalize(source.Settings.Url, out var url) ? url.AbsoluteUri : source.Settings.Url)}\n{source.MachineId}";

    /// <summary>A cached answer, or a fresh one (kept when there's room). Failures throw and aren't cached.</summary>
    private async Task<T> GetAsync<T>(string key, TimeSpan lifetime, Func<Task<T>> load)
        where T : notnull
    {
        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            return cached;
        }

        var value = await load();
        _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
        return value;
    }

    private sealed record ItemSection(bool Found, string? SectionId);
}
