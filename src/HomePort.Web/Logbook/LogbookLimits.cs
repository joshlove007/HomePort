using System.Threading.RateLimiting;

namespace HomePort.Web.Logbook;

/// <summary>
/// The Logbook routes' limit per token (docs/logbook-events.md §9), taken after the token is accepted, so junk with a
/// good token costs no more than this. It replaces the admin API's read and write limits there.
/// </summary>
internal sealed class LogbookLimits : IDisposable
{
    public const int Burst = 300;
    public const int PerSecond = 5;
    private const int MinuteRefillSeconds = 1;
    private const int HourRefillSeconds = 6;

    private readonly PartitionedRateLimiter<string> _tokens;
    private readonly PartitionedRateLimiter<string> _heartbeats = Bucket(2, 1, TimeSpan.FromSeconds(30));
    private readonly PartitionedRateLimiter<string> _perMinute = Bucket(60, 1, TimeSpan.FromSeconds(MinuteRefillSeconds));
    private readonly PartitionedRateLimiter<string> _perHour = Bucket(600, 1, TimeSpan.FromSeconds(HourRefillSeconds));
    private readonly Lock _sources = new();

    /// <param name="tokenRefill">How often a token's bucket refills; tests of the limit make it long.</param>
    public LogbookLimits(TimeSpan? tokenRefill = null) => _tokens = Bucket(Burst, PerSecond, tokenRefill ?? TimeSpan.FromSeconds(1));

    /// <summary>Takes one request from the token's bucket; over the limit, the seconds to wait (else null).</summary>
    public int? Take(string token)
    {
        using var lease = _tokens.AttemptAcquire(token);
        return lease.IsAcquired ? null : RetryAfter(lease);
    }

    /// <summary>
    /// The per-source limit of a verified event (§9): heartbeats 2 a minute; events 60 a minute and 600 an hour. A refused
    /// event takes nothing. Returns the seconds to wait, else null.
    /// </summary>
    public int? TakeSource(string source, bool heartbeat)
    {
        lock (_sources)
        {
            if (heartbeat)
            {
                using var beat = _heartbeats.AttemptAcquire(source);
                return beat.IsAcquired ? null : RetryAfter(beat);
            }

            // Only whole tokens count: a zero-permit try would pass on a fraction a real one can't take. A refusal doesn't try
            // the empty bucket, which may refill in between and lose that token.
            var minuteEmpty = _perMinute.GetStatistics(source)!.CurrentAvailablePermits < 1;
            var hourEmpty = _perHour.GetStatistics(source)!.CurrentAvailablePermits < 1;
            if (minuteEmpty || hourEmpty)
            {
                return hourEmpty ? HourRefillSeconds : MinuteRefillSeconds;
            }

            // Both have one, and only this takes from them.
            _perMinute.AttemptAcquire(source).Dispose();
            _perHour.AttemptAcquire(source).Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        _tokens.Dispose();
        _heartbeats.Dispose();
        _perMinute.Dispose();
        _perHour.Dispose();
    }

    private static int RetryAfter(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : 1;

    private static PartitionedRateLimiter<string> Bucket(int burst, int refill, TimeSpan every) => PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = burst,
            TokensPerPeriod = refill,
            ReplenishmentPeriod = every,
            QueueLimit = 0,
        }));
}
