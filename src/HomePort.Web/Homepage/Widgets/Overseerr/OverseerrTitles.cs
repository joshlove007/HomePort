using System.Collections.Concurrent;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>
/// Titles of requested movies and series. Seerr's request list only names them by TMDB id, so each one is looked up
/// once and kept for an hour, per Seerr server. Only ids from Seerr's own request list come here, never ones a caller
/// sent, and the cache has a fixed size (entries are only added while there's room).
/// </summary>
internal sealed class OverseerrTitles : IDisposable
{
    public const int MaxEntries = 2000;

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private const int ParallelLookups = 4;

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    public async Task<IReadOnlyDictionary<(string Type, int Id), SeerrTitle>> GetAsync(
        OverseerrConnection connection, IEnumerable<(string Type, int Id)> wanted, CancellationToken cancellationToken)
    {
        var found = new ConcurrentDictionary<(string Type, int Id), SeerrTitle>();
        using var parallel = new SemaphoreSlim(ParallelLookups);
        await Task.WhenAll(wanted.Distinct().Select(async key =>
        {
            var cacheKey = $"{connection.Address}\n{key.Type}\n{key.Id}";
            if (_cache.TryGetValue(cacheKey, out SeerrTitle? cached) && cached is not null)
            {
                found[key] = cached;
                return;
            }

            await parallel.WaitAsync(cancellationToken);
            try
            {
                if (await connection.Client.GetTitleAsync(connection.Caller, key.Type, key.Id, cancellationToken) is { } title)
                {
                    _cache.Set(cacheKey, title, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
                    found[key] = title;
                }
            }
            catch (IntegrationException)
            {
                // Seerr can't describe this one (gone from TMDB, say): it's listed without a name.
            }
            finally
            {
                parallel.Release();
            }
        }));
        return found;
    }

    public void Dispose() => _cache.Dispose();
}
