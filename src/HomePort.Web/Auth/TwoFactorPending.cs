using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth;

/// <summary>
/// A password sign-in waiting for its two-factor code. Kept in server memory for five minutes, so the password (needed
/// by the signed-in hooks for SSO) never goes back to the browser; the page only carries a random key.
/// </summary>
internal sealed class TwoFactorPending(IMemoryCache cache)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    internal sealed record Entry(int UserId, string Method, bool Created, string Password, bool Remember, string ReturnUrl)
    {
        public override string ToString() => $"Entry {{ UserId = {UserId}, Method = {Method} }}";
    }

    public string Add(Entry entry)
    {
        var key = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        cache.Set(CacheKey(key), entry, Lifetime);
        return key;
    }

    public Entry? Get(string? key) =>
        !string.IsNullOrEmpty(key) && cache.TryGetValue(CacheKey(key), out Entry? entry) ? entry : null;

    public void Remove(string key) => cache.Remove(CacheKey(key));

    private static string CacheKey(string key) => "signin-2fa:" + key;
}
