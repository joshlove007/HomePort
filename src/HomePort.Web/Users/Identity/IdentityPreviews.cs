using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// What the "User attributes" admin page previews with: the claims of each Admin's own latest single sign-on (per
/// provider, kept in memory only, for a day, never written anywhere), and a small rate limit on directory lookups.
/// Claims that could hold a secret are dropped before they're kept.
/// </summary>
internal sealed class IdentityPreviews(TimeProvider time)
{
    public static readonly TimeSpan ClaimsLifetime = TimeSpan.FromDays(1);

    /// <summary>At most this many directory previews per Admin in <see cref="LookupWindow"/>.</summary>
    public const int MaxLookups = 10;

    public static readonly TimeSpan LookupWindow = TimeSpan.FromMinutes(5);

    private static readonly string[] Dropped = ["nonce", "at_hash", "c_hash", "s_hash", "sid", "_claim_names", "_claim_sources", "uti", "rh", "aio", "xms_cc"];

    private readonly ConcurrentDictionary<(int UserId, string Provider), (DateTimeOffset At, JsonElement Claims)> _claims = new();
    private readonly ConcurrentDictionary<int, Queue<DateTimeOffset>> _lookups = new();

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
        _claims[(userId, providerId)] = (time.GetUtcNow(), document.RootElement.Clone());
    }

    /// <summary>The claims an Admin's latest sign-in with <paramref name="providerId"/> had, or null (none, or more than a day ago).</summary>
    public (DateTimeOffset At, JsonElement Claims)? LastClaims(int userId, string providerId)
    {
        if (!_claims.TryGetValue((userId, providerId), out var entry))
        {
            return null;
        }

        if (time.GetUtcNow() - entry.At > ClaimsLifetime)
        {
            _claims.TryRemove((userId, providerId), out _);
            return null;
        }

        return entry;
    }

    /// <summary>Counts a directory preview for <paramref name="userId"/>; false when they've had <see cref="MaxLookups"/> recently.</summary>
    public bool TryLookup(int userId)
    {
        var now = time.GetUtcNow();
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
