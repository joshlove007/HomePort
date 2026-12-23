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

    private readonly PartitionedRateLimiter<string> _tokens = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = Burst,
            TokensPerPeriod = PerSecond,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = 0,
        }));

    /// <summary>Takes one request from the token's bucket; over the limit, the seconds to wait (else null).</summary>
    public int? Take(string token)
    {
        using var lease = _tokens.AttemptAcquire(token);
        return lease.IsAcquired ? null
            : lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : 1;
    }

    public void Dispose() => _tokens.Dispose();
}
