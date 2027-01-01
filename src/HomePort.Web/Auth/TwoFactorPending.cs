using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Auth;

/// <summary>
/// Password sign-ins waiting for their two-factor code, kept in server memory for five minutes; the page only carries a
/// random key. Bounded: at most <see cref="PerAccount"/> per account (a new one replaces the oldest) and
/// <c>maxTotal</c> in all (a new one is refused while full). The password, which the signed-in hooks need for SSO, is
/// kept encrypted and only decrypted when the sign-in completes. A directory photo the password check read as the person
/// (<see cref="DirectoryPhoto"/>) is kept with it for the profile picture hook, never sent to the browser, and bounded
/// too: at most <see cref="MaxPhotoBytes"/> each and <see cref="MaxTotalPhotoBytes"/> in all (beyond that it's dropped
/// and the hook falls back to the lookup account).
/// </summary>
internal sealed class TwoFactorPending(TimeProvider time, IDataProtectionProvider dataProtection, int maxTotal = 5_000)
{
    public const int PerAccount = 3;
    public const int MaxPhotoBytes = 512 * 1024;
    public const long MaxTotalPhotoBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly IDataProtector _protector = dataProtection.CreateProtector(IdentityProtectionNames.HomePort.TwoFactorPendingPurpose);
    private readonly Dictionary<string, Stored> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<string>> _byUser = [];
    private readonly Lock _lock = new();
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;
    private long _photoBytes;

    /// <summary>
    /// What a challenge remembers. <see cref="SecurityStamp"/> is the user's stamp when it was issued: if it changed
    /// since (password changed, signed out everywhere, 2FA reset, locked or disabled), the challenge is void.
    /// <see cref="PasswordExpires"/> is the password's expiry a directory sign-in read, for the session.
    /// </summary>
    internal sealed record Entry(int UserId, string Method, bool Created, bool Remember, string ReturnUrl, string SecurityStamp, DateTime? PasswordExpires = null);

    private sealed record Stored(Entry Entry, string ProtectedPassword, DateTimeOffset Expires, DirectoryPhoto? Photo);

    /// <summary>The new challenge's key, or null when too many are outstanding.</summary>
    public string? Add(Entry entry, string password, DirectoryPhoto? photo = null)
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
                if (_byKey.Remove(keys[0], out var oldest))
                {
                    _photoBytes -= PhotoBytes(oldest.Photo);
                }

                keys.RemoveAt(0);
            }

            var key = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var photoBytes = PhotoBytes(photo);
            if (photoBytes > MaxPhotoBytes || _photoBytes + photoBytes > MaxTotalPhotoBytes)
            {
                photo = null;
                photoBytes = 0;
            }

            _photoBytes += photoBytes;
            _byKey[key] = new Stored(entry, _protector.Protect(password), now + Lifetime, photo);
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
    public string? Take(string key) => Take(key, out _);

    /// <summary>Like <see cref="Take(string)"/>, also handing back the directory photo kept with the challenge.</summary>
    public string? Take(string key, out DirectoryPhoto? photo)
    {
        photo = null;
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_byKey.TryGetValue(key, out var stored))
            {
                return null;
            }

            Remove(key, stored.Entry.UserId);
            if (stored.Expires <= now)
            {
                return null;
            }

            photo = stored.Photo;
            return _protector.Unprotect(stored.ProtectedPassword);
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

    internal long PhotoBytesHeld
    {
        get
        {
            lock (_lock)
            {
                return _photoBytes;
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

    private static int PhotoBytes(DirectoryPhoto? photo) => photo?.Photo?.Length ?? 0;

    private void Remove(string key, int userId)
    {
        if (_byKey.Remove(key, out var stored))
        {
            _photoBytes -= PhotoBytes(stored.Photo);
        }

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
