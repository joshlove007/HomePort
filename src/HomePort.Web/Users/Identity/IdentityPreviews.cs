using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// What the "User attributes" admin page previews with: the claims of each Admin's own latest single sign-on (per
/// provider, kept in memory only, for a day, never written anywhere), and a small rate limit on directory lookups.
/// Claims that could hold a secret are dropped before they're kept, and a timer drops claims older than a day whether
/// or not anyone opens the preview again.
/// </summary>
internal sealed class IdentityPreviews : IDisposable
{
    public static readonly TimeSpan ClaimsLifetime = TimeSpan.FromDays(1);

    /// <summary>How often claims older than <see cref="ClaimsLifetime"/> are dropped.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    /// <summary>At most this many directory previews per Admin in <see cref="LookupWindow"/>.</summary>
    public const int MaxLookups = 10;

    public static readonly TimeSpan LookupWindow = TimeSpan.FromMinutes(5);

    private static readonly string[] Dropped = ["nonce", "at_hash", "c_hash", "s_hash", "sid", "_claim_names", "_claim_sources", "uti", "rh", "aio", "xms_cc"];

    private readonly TimeProvider _time;
    private readonly ITimer _sweep;
    private readonly ConcurrentDictionary<(int UserId, string Provider), (DateTimeOffset At, JsonElement Claims)> _claims = new();
    private readonly ConcurrentDictionary<int, Queue<DateTimeOffset>> _lookups = new();

    public IdentityPreviews(TimeProvider time)
    {
        _time = time;
        _sweep = time.CreateTimer(_ => DropExpiredClaims(), null, SweepInterval, SweepInterval);
    }

    /// <summary>How many Admins' claims are kept right now.</summary>
    internal int KeptClaims => _claims.Count;

    /// <summary>Keeps an Admin's claims from a sign-in with <paramref name="providerId"/>, replacing earlier ones.</summary>
    public void RememberClaims(int userId, string providerId, JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var kept = new JsonObject();
        foreach (var claim in claims.EnumerateObject())
        {
            if (!Dropped.Contains(claim.Name, StringComparer.OrdinalIgnoreCase) && IdentityMapping.IsAllowedName(claim.Name, directory: false))
            {
                kept[claim.Name] = JsonNode.Parse(claim.Value.GetRawText());
            }
        }

        using var document = JsonDocument.Parse(kept.ToJsonString());
        _claims[(userId, providerId)] = (_time.GetUtcNow(), document.RootElement.Clone());
    }

    /// <summary>The claims an Admin's latest sign-in with <paramref name="providerId"/> had, or null (none, or more than a day ago).</summary>
    public (DateTimeOffset At, JsonElement Claims)? LastClaims(int userId, string providerId)
    {
        if (!_claims.TryGetValue((userId, providerId), out var entry))
        {
            return null;
        }

        if (_time.GetUtcNow() - entry.At > ClaimsLifetime)
        {
            _claims.TryRemove(KeyValuePair.Create((userId, providerId), entry));
            return null;
        }

        return entry;
    }

    /// <summary>Drops every Admin's claims older than <see cref="ClaimsLifetime"/> (the timer's job; a newer sign-in's claims stay).</summary>
    internal void DropExpiredClaims()
    {
        var now = _time.GetUtcNow();
        foreach (var entry in _claims)
        {
            if (now - entry.Value.At > ClaimsLifetime)
            {
                _claims.TryRemove(entry);
            }
        }
    }

    public void Dispose() => _sweep.Dispose();

    /// <summary>Counts a directory preview for <paramref name="userId"/>; false when they've had <see cref="MaxLookups"/> recently.</summary>
    public bool TryLookup(int userId)
    {
        var now = _time.GetUtcNow();
        var queue = _lookups.GetOrAdd(userId, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.TryPeek(out var oldest) && now - oldest > LookupWindow)
            {
                queue.Dequeue();
            }

            if (queue.Count >= MaxLookups)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }
}
