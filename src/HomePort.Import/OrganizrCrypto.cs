using System.Security.Cryptography;
using System.Text;

namespace HomePort.Import;

/// <summary>
/// Organizr's encryption of password-type config values (docs/spec/data-model.md §3): AES-256-CBC with PKCS#7
/// padding, key and IV derived from the bytes of <c>organizrHash</c>, stored as Base64 without IV or MAC.
/// Only decryption is needed: imported secrets are re-protected with HomePort's own keys straight away.
/// </summary>
internal static class OrganizrCrypto
{
    private const string IvFiller = "0123456789abcdefghijklmnopqrstuvwxyz!@#$%^&*";

    /// <summary>False when the value isn't valid ciphertext for this hash (often plain text that was never encrypted).</summary>
    public static bool TryDecrypt(string organizrHash, string storedValue, out string plaintext)
    {
        plaintext = string.Empty;
        var buffer = new byte[storedValue.Length];
        if (!Convert.TryFromBase64String(storedValue.Trim(), buffer, out var length) || length == 0 || length % 16 != 0)
        {
            return false;
        }

        var (key, iv) = KeyAndIv(organizrHash);
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            var bytes = aes.DecryptCbc(buffer.AsSpan(0, length), iv, PaddingMode.PKCS7);
            plaintext = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Key: the hash's UTF-8 bytes padded with zeros or cut to 32. IV: its first 16 bytes, topped up from a fixed string when shorter.</summary>
    internal static (byte[] Key, byte[] Iv) KeyAndIv(string organizrHash)
    {
        var hashBytes = Encoding.UTF8.GetBytes(organizrHash);

        var key = new byte[32];
        hashBytes.AsSpan(0, Math.Min(hashBytes.Length, key.Length)).CopyTo(key);

        var iv = new byte[16];
        if (hashBytes.Length >= iv.Length)
        {
            hashBytes.AsSpan(0, iv.Length).CopyTo(iv);
        }
        else
        {
            hashBytes.CopyTo(iv, 0);
            Encoding.ASCII.GetBytes(IvFiller).AsSpan(0, iv.Length - hashBytes.Length).CopyTo(iv.AsSpan(hashBytes.Length));
        }

        return (key, iv);
    }
}
