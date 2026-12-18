using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// Shares each *arr read among everyone looking: a result is kept for <see cref="CacheFor"/> (a failure for
/// <see cref="FailureCacheFor"/>) and only one read per slot (an app's calendar, an app's queue) runs at a time, so
/// however many people (or pages on other sites) ask, each app gets at most a couple of calls a minute. The read
/// belongs to no viewer: it has its own <see cref="FetchTimeout"/>, so the viewer who started it leaving doesn't cancel
/// it for the others. The slots are fixed by the code (two per app); a slot keeps one result, for one key (the servers,
/// API key and query), so a settings change is read afresh.
/// </summary>
internal sealed class ArrFeed(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>How long one shared read may take, the bodies included, before its servers count as unreachable.</summary>
    internal TimeSpan FetchTimeout { get; init; } = IntegrationHttp.DefaultTimeout;

    public async Task<ArrResult<T>> GetAsync<T>(string slot, string key, Func<CancellationToken, Task<ArrResult<T>>> read, CancellationToken cancellationToken)
    {
        var entry = SlotFor(slot);
        if (Cached<T>(entry, key) is { } hit)
        {
            return hit;
        }

        await entry.Gate.WaitAsync(cancellationToken);
        if (Cached<T>(entry, key) is { } fresh)
        {
            entry.Gate.Release();
            return fresh;
        }

        // ReadAndCacheAsync releases the gate when the read ends, not when this caller stops waiting for it.
        return await ReadAndCacheAsync(entry, key, read).WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var slot in _slots.Values)
            {
                slot.Gate.Dispose();
            }
        }
    }

    private async Task<ArrResult<T>> ReadAndCacheAsync<T>(Slot entry, string key, Func<CancellationToken, Task<ArrResult<T>>> read)
    {
        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout);
            var result = await read(timeout.Token);
            lock (_lock)
            {
                entry.Value = (key, time.GetUtcNow() + (result.AnyOk ? CacheFor : FailureCacheFor), result);
            }

            return result;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private ArrResult<T>? Cached<T>(Slot entry, string key)
    {
        lock (_lock)
        {
            return entry.Value is { } value && value.Key == key && time.GetUtcNow() < value.Until ? value.Result as ArrResult<T> : null;
        }
    }

    private Slot SlotFor(string name)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(name, out var slot))
            {
                _slots[name] = slot = new Slot();
            }

            return slot;
        }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public (string Key, DateTimeOffset Until, object Result)? Value { get; set; }
    }
}
