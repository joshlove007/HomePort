using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SelfService;

/// <summary>
/// The links emailed for a password reset or to confirm a registration (<see cref="AccountToken"/>): 32 random bytes,
/// URL-safe. Only their SHA-256 is stored. A token is looked up by that hash, works until it expires, and is deleted
/// the moment it's used (inside the caller's write transaction, so two uses racing can't both win).
/// </summary>
internal static class AccountTokens
{
    public static readonly TimeSpan ResetLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RegisterLifetime = TimeSpan.FromHours(24);

    /// <summary>Longest token accepted from a request; real ones are 43 characters.</summary>
    public const int MaxLength = 100;

    /// <summary>Adds a token row to <paramref name="db"/> (saved with the caller's next SaveChanges) and returns the token itself.</summary>
    public static string Issue(HomePortDb db, AccountToken row, DateTime now, TimeSpan lifetime)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        row.TokenHash = Hash(token);
        row.Created = now;
        row.Expires = now + lifetime;
        db.AccountTokens.Add(row);
        return token;
    }

    /// <summary>The unexpired token row for <paramref name="token"/> of <paramref name="purpose"/>, or null.</summary>
    public static async Task<AccountToken?> FindAsync(HomePortDb db, string purpose, string? token, DateTime now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxLength)
        {
            return null;
        }

        var hash = Hash(token);
        return await db.AccountTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.Purpose == purpose && t.Expires > now, cancellationToken);
    }

    /// <summary>Deletes the row (the token is used up). False when another request used it first.</summary>
    public static async Task<bool> ConsumeAsync(HomePortDb db, AccountToken row, CancellationToken cancellationToken) =>
        await db.AccountTokens.Where(t => t.Id == row.Id).ExecuteDeleteAsync(cancellationToken) == 1;

    /// <summary>Drops expired tokens. Cheap (indexed), so it runs whenever tokens are issued.</summary>
    public static Task PurgeExpiredAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken) =>
        db.AccountTokens.Where(t => t.Expires <= now).ExecuteDeleteAsync(cancellationToken);

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
