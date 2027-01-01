using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Web.Auth;

/// <summary>
/// RFC 6238 time-based one-time passwords (SHA-1, 6 digits, 30 second steps), what authenticator apps use, plus
/// one-time recovery codes. Secrets are base32 text like Organizr's <c>google::&lt;secret&gt;</c>.
/// </summary>
internal static class Totp
{
    public const int StepSeconds = 30;

    /// <summary>
    /// Steps either side of now that still count. Organizr allows five (2.5 minutes); HomePort allows one, which is
    /// what authenticator apps expect, and never accepts the same step twice.
    /// </summary>
    public const int Window = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>Whether codes can be computed with <paramref name="secret"/>: base32 text that decodes to a key.</summary>
    public static bool IsUsableSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return false;
        }

        try
        {
            return FromBase32(secret).Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Code(string secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        // RFC 6238 and every authenticator app use HMAC-SHA1 here; that's what the standard requires, not a choice.
#pragma warning disable CA5350
        var hash = HMACSHA1.HashData(FromBase32(secret), counter);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0f;
        var value = (BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & 0x7fffffff) % 1_000_000;
        return value.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The step <paramref name="code"/> belongs to, if it's valid now and newer than <paramref name="lastUsedStep"/>.</summary>
    public static long? Match(string secret, string? code, DateTimeOffset now, long? lastUsedStep)
    {
        code = code?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        var current = StepAt(now);
        for (var step = current - Window; step <= current + Window; step++)
        {
            if (step > (lastUsedStep ?? long.MinValue) &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(code)))
            {
                return step;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="code"/> is the right code for <paramref name="lastUsedStep"/>, the last one used, while it's still
    /// on the screen: not a wrong one, but it doesn't work twice.
    /// </summary>
    public static bool WasUsed(string secret, string? code, DateTimeOffset now, long? lastUsedStep) =>
        lastUsedStep is { } last && Match(secret, code, now, last - 1) == last;

    /// <summary>The <c>otpauth://</c> link authenticator apps read from the QR code.</summary>
    public static string OtpAuthUri(string issuer, string account, string secret) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period={StepSeconds}";

    /// <summary>Ten random codes like <c>k3m9q-7xw2p</c>, shown once.</summary>
    public static IReadOnlyList<string> NewRecoveryCodes()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        return [.. Enumerable.Range(0, 10).Select(_ => RandomNumberGenerator.GetString(alphabet, 5) + "-" + RandomNumberGenerator.GetString(alphabet, 5))];
    }

    /// <summary>What's stored for a set of recovery codes: their SHA-256 hashes, space separated (the codes are random, so no salt is needed).</summary>
    public static string HashRecoveryCodes(IEnumerable<string> codes) => string.Join(' ', codes.Select(HashRecoveryCode));

    /// <summary>Whether <paramref name="code"/> can only be a recovery code: one from an app is digits.</summary>
    public static bool LooksLikeRecoveryCode(string code) => code.Any(char.IsAsciiLetter);

    /// <summary>How many recovery codes are left in what's stored.</summary>
    public static int RecoveryCodesLeft(string? stored) => stored?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length ?? 0;

    /// <summary>
    /// If <paramref name="code"/> is one of the stored recovery codes, returns the stored list without it; otherwise null.
    /// </summary>
    public static string? UseRecoveryCode(string? stored, string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(stored) || normalized is not { Length: 11 } || normalized[5] != '-')
        {
            return null;
        }

        var hash = HashRecoveryCode(normalized);
        var remaining = stored.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var index = remaining.FindIndex(h => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h), Encoding.ASCII.GetBytes(hash)));
        if (index < 0)
        {
            return null;
        }

        remaining.RemoveAt(index);
        return string.Join(' ', remaining);
    }

    private static string HashRecoveryCode(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    internal static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var builder = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                builder.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            builder.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return builder.ToString();
    }

    internal static byte[] FromBase32(string text)
    {
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in text.ToUpperInvariant())
        {
            if (c is '=' or ' ' or '-')
            {
                continue;
            }

            var value = Base32Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException("Not a base32 TOTP secret");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. output];
    }
}
