using System.Security.Cryptography;
using System.Text;
using HomePort.Integrations;
using HomePort.Web.Homepage.Widgets.Arr;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>What one feed gave for a window: its events, or why there are none. <see cref="Partial"/>: the feed had more than HomePort reads.</summary>
internal sealed record IcalReading(UpstreamOutcome Outcome, IReadOnlyList<CalendarEvent> Events, bool Partial = false);

/// <summary>
/// Downloads and reads iCal feeds: one GET of the address through the <c>ical</c> integration client (timeout, size limit,
/// no cookies, the feeds' certificate options), following up to <see cref="MaxRedirects"/> redirects on the same host.
/// A feed's events for a window are shared by every viewer through <see cref="IcalFeedCache"/>. Nothing here logs or
/// returns an address: it can carry a private token.
/// </summary>
internal static partial class IcalSource
{
    public const string ClientName = "ical";

    /// <summary>The largest feed read.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    public const int MaxRedirects = 3;

    /// <summary>One request's timeout (the body included), or the integrations' own when that's shorter.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The feed's events in <paramref name="window"/>, from the shared cache or one download for everyone.</summary>
    public static Task<IcalReading> ReadAsync(IServiceProvider services, IcalFeed feed, CalendarSettings settings, CalendarWindow window, CancellationToken cancellationToken)
    {
        // A shared read can outlive the request that started it, so it gets a scope of its own for its whole life
        // (typed clients are made from it on every redirect), never the request's.
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var timeout = Timeout(services);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(IcalSource));
        return services.GetRequiredService<IcalFeedCache>().GetAsync(
            feed.Index, Key(feed, settings, window),
            async token =>
            {
                await using var scope = scopes.CreateAsyncScope();
                return await FetchAsync(scope.ServiceProvider.GetRequiredService<IntegrationClients>(), timeout, feed, settings, window, logger, token);
            },
            cancellationToken);
    }

    public static TimeSpan Timeout(IServiceProvider services)
    {
        var configured = services.GetRequiredService<IOptions<IntegrationHttpOptions>>().Value.RequestTimeout;
        return configured < RequestTimeout ? configured : RequestTimeout;
    }

    /// <summary>One uncached download and read. Never throws: whatever goes wrong is the outcome, and only its kind is logged.</summary>
    public static async Task<IcalReading> FetchAsync(
        IntegrationClients clients, TimeSpan timeout, IcalFeed feed, CalendarSettings settings, CalendarWindow window, ILogger logger, CancellationToken cancellationToken)
    {
        if (!IcalAddress.TryParse(feed.Url, out var address, out var credentials))
        {
            return new IcalReading(UpstreamOutcome.BadAnswer, []);
        }

        var number = feed.Index + 1;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                var server = IntegrationServer.Create(address.GetLeftPart(UriPartial.Authority), settings.IcalDisableCertCheck, settings.IcalUseCustomCertificate, timeout)
                    ?? throw new HttpRequestException("Unusable address.");
                var answer = await clients.Create<IcalClient>(ClientName, server).GetAsync(address, credentials, MaxBytes, cancellationToken);
                if (answer.Location is { } next)
                {
                    if (!IcalAddress.MayFollow(address, next))
                    {
                        LogRefused(logger, number, "a redirect to another host");
                        return new IcalReading(UpstreamOutcome.BadAnswer, []);
                    }

                    address = next;
                    continue;
                }

                if (answer.Body is not { } body)
                {
                    LogRefused(logger, number, answer.TooBig ? $"more than {MaxBytes / (1024 * 1024)} MB" : $"status {(int)answer.Status}");
                    return new IcalReading(answer.TooBig ? UpstreamOutcome.BadAnswer : Upstream.Failure(answer.Status), []);
                }

                var text = Encoding.UTF8.GetString(body).TrimStart('\uFEFF');
                if (IcalCalendar.Read(text) is not { } calendar)
                {
                    LogRefused(logger, number, "something that isn't an iCal calendar");
                    return new IcalReading(UpstreamOutcome.BadAnswer, []);
                }

                var expansion = calendar.Expand(feed.Index, window, cancellationToken);
                if (expansion.Partial)
                {
                    LogPartial(logger, number);
                }

                return new IcalReading(UpstreamOutcome.Ok, expansion.Events, expansion.Partial);
            }

            LogRefused(logger, number, "too many redirects");
            return new IcalReading(UpstreamOutcome.BadAnswer, []);
        }
        catch (Exception exception)
        {
            // The text can carry the address; the type says enough.
            LogFailed(logger, number, exception.GetType().Name);
            return new IcalReading(Upstream.OutcomeOf(exception), []);
        }
    }

    /// <summary>What a reading depends on: the address (hashed, never kept as it is), the certificate options and the window.</summary>
    private static string Key(IcalFeed feed, CalendarSettings settings, CalendarWindow window)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(feed.Url)));
        return $"{hash}|{settings.IcalDisableCertCheck}|{settings.IcalUseCustomCertificate}|{window.First:O}|{window.Last:O}|{window.Zone.Id}";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "iCal feed {Feed} not read: it gave {Reason}.")]
    private static partial void LogRefused(ILogger logger, int feed, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "iCal feed {Feed} has more than HomePort reads; only part of it is shown.")]
    private static partial void LogPartial(ILogger logger, int feed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "iCal feed {Feed} couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, int feed, string error);
}

/// <summary>
/// Shares each feed's reading among everyone looking, like <c>ArrFeed</c> does for the apps: kept for
/// <see cref="CacheFor"/> (a failure for <see cref="FailureCacheFor"/>), one download per feed at a time, with its own
/// <see cref="FetchTimeout"/> so the viewer who started it leaving doesn't cancel it for the others. There's a slot per
/// place in the feed list (at most <see cref="CalendarSettings.MaxFeeds"/>); a slot keeps one reading for one key (the
/// address, certificate options and window), so a settings change or a new day is read afresh.
/// </summary>
internal sealed class IcalFeedCache(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<int, Slot> _slots = [];

    internal TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(45);

    public async Task<IcalReading> GetAsync(int slot, string key, Func<CancellationToken, Task<IcalReading>> read, CancellationToken cancellationToken)
    {
        var entry = SlotFor(slot);
        if (Cached(entry, key) is { } hit)
        {
            return hit;
        }

        await entry.Gate.WaitAsync(cancellationToken);
        if (Cached(entry, key) is { } fresh)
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

    private async Task<IcalReading> ReadAndCacheAsync(Slot entry, string key, Func<CancellationToken, Task<IcalReading>> read)
    {
        try
        {
            IcalReading result;
            using (var timeout = new CancellationTokenSource(FetchTimeout, time))
            {
                try
                {
                    // Bounded even if something under the read doesn't honour its token.
                    result = await read(timeout.Token).WaitAsync(FetchTimeout + TimeSpan.FromSeconds(1), time);
                }
                catch (TimeoutException)
                {
                    result = new IcalReading(UpstreamOutcome.Unreachable, []);
                }
            }

            lock (_lock)
            {
                entry.Value = (key, time.GetUtcNow() + (result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor), result);
            }

            return result;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private IcalReading? Cached(Slot entry, string key)
    {
        lock (_lock)
        {
            return entry.Value is { } value && value.Key == key && time.GetUtcNow() < value.Until ? value.Result : null;
        }
    }

    private Slot SlotFor(int index)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(index, out var slot))
            {
                _slots[index] = slot = new Slot();
            }

            return slot;
        }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public (string Key, DateTimeOffset Until, IcalReading Result)? Value { get; set; }
    }
}
