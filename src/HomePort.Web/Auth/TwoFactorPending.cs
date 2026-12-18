using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Auth;

/// <summary>
/// Password sign-ins waiting for their two-factor code, kept in server memory for five minutes; the page only carries a
/// random key. Bounded: at most <see cref="PerAccount"/> per account (a new one replaces the oldest) and
/// <c>maxTotal</c> in all (a new one is refused while full). The password, which the signed-in hooks need for SSO, is
/// kept encrypted and only decrypted when the sign-in completes.
/// </summary>
internal sealed class TwoFactorPending(TimeProvider time, IDataProtectionProvider dataProtection, int maxTotal = 5_000)
{
    public const int PerAccount = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("HomePort.SignIn.TwoFactorPending");
    private readonly Dictionary<string, Stored> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<string>> _byUser = [];
    private readonly Lock _lock = new();
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    /// <summary>
    /// What a challenge remembers. <see cref="SecurityStamp"/> is the user's stamp when it was issued: if it changed
    /// since (password changed, signed out everywhere, 2FA reset, locked or disabled), the challenge is void.
    /// </summary>
    internal sealed record Entry(int UserId, string Method, bool Created, bool Remember, string ReturnUrl, string SecurityStamp);

    private sealed record Stored(Entry Entry, string ProtectedPassword, DateTimeOffset Expires);

    /// <summary>The new challenge's key, or null when too many are outstanding.</summary>
    public string? Add(Entry entry, string password)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            // Expired challenges (and their encrypted passwords) are dropped at least once a minute, and whenever it's full.
            if (now - _lastSweep >= TimeSpan.FromMinutes(1))
            {
                RemoveExpired(now);
            }

            if (_byKey.Count >= maxTotal)
            {
                RemoveExpired(now);
                if (_byKey.Count >= maxTotal)
                {
                    return null;
                }
            }

            if (!_byUser.TryGetValue(entry.UserId, out var keys))
            {
                _byUser[entry.UserId] = keys = [];
            }

            keys.RemoveAll(k => !_byKey.TryGetValue(k, out var s) || s.Expires <= now);
            while (keys.Count >= PerAccount)
            {
                _byKey.Remove(keys[0]);
                keys.RemoveAt(0);
            }

            var key = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            _byKey[key] = new Stored(entry, _protector.Protect(password), now + Lifetime);
            keys.Add(key);
            return key;
        }
    }

    public Entry? Get(string? key)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return !string.IsNullOrEmpty(key) && _byKey.TryGetValue(key, out var stored) && stored.Expires > now ? stored.Entry : null;
        }
    }

    /// <summary>Ends the challenge and hands back its password, for completing the sign-in; null when it's gone or expired.</summary>
    public string? Take(string key)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_byKey.TryGetValue(key, out var stored))
            {
                return null;
            }

            Remove(key, stored.Entry.UserId);
            return stored.Expires > now ? _protector.Unprotect(stored.ProtectedPassword) : null;
        }
    }

    public void Remove(string key)
    {
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out var stored))
            {
                Remove(key, stored.Entry.UserId);
            }
        }
    }

    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _byKey.Count;
            }
        }
    }

    private void Remove(string key, int userId)
    {
        _byKey.Remove(key);
        if (_byUser.TryGetValue(userId, out var keys))
        {
            keys.Remove(key);
            if (keys.Count == 0)
            {
                _byUser.Remove(userId);
            }
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        _lastSweep = now;
        foreach (var (key, stored) in _byKey.Where(pair => pair.Value.Expires <= now).ToList())
        {
            Remove(key, stored.Entry.UserId);
        }
    }
}
