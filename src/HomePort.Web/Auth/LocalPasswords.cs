using HomePort.Data;
using Microsoft.AspNetCore.Identity;

namespace HomePort.Web.Auth;

/// <summary>
/// Local password hashes. New ones are ASP.NET Core Identity's PBKDF2 format; imported Organizr bcrypt hashes
/// (<c>$2a$</c>, <c>$2b$</c>, <c>$2x$</c>, <c>$2y$</c>) still verify and are replaced on the next successful sign-in.
/// </summary>
internal static class LocalPasswords
{
    private static readonly PasswordHasher<User> Hasher = new();

    // Verified against when there's no account, so "no such user" takes as long as "wrong password".
    private static readonly string DummyHash = Hasher.HashPassword(null!, "not a real password");

    public static string Hash(User user, string password) => Hasher.HashPassword(user, password);

    /// <summary>True when <paramref name="password"/> matches; <paramref name="needsRehash"/> says the stored hash should be replaced with a fresh one.</summary>
    public static bool Verify(User user, string password, out bool needsRehash)
    {
        needsRehash = false;
        var stored = user.PasswordHash;
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(password))
        {
            // So an account without a password doesn't answer sooner either.
            SpendTimeAsIfVerifying(password ?? string.Empty);
            return false;
        }

        if (IsBcrypt(stored))
        {
            needsRehash = true;
            try
            {
                return BCrypt.Net.BCrypt.Verify(password, stored);
            }
            catch (BCrypt.Net.SaltParseException)
            {
                return false;
            }
        }

        try
        {
            var result = Hasher.VerifyHashedPassword(user, stored, password);
            needsRehash = result == PasswordVerificationResult.SuccessRehashNeeded;
            return result != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static void SpendTimeAsIfVerifying(string password) =>
        Hasher.VerifyHashedPassword(null!, DummyHash, password);

    // The format docs/import.md describes: $2a$, $2b$, $2x$ or $2y$ and 60 characters, which PBKDF2 hashes never are.
    private static bool IsBcrypt(string hash) =>
        hash.Length == 60 && hash[0] == '$' && hash[1] == '2' && hash[2] is 'a' or 'b' or 'x' or 'y' && hash[3] == '$';
}
