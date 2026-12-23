using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Web.Logbook;

/// <summary>Logbook signing keys (docs/logbook-events.md §2.3) and the six pairing words (§5.3).</summary>
internal static class LogbookKeys
{
    public const int SpkiLength = 91;

    // SubjectPublicKeyInfo of an uncompressed P-256 point, up to the point's 04 byte: the only form taken.
    private static readonly byte[] P256Prefix = Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D03010703420004");

    private static readonly Lazy<string[]> Words = new(() =>
    {
        using var stream = typeof(LogbookKeys).Assembly.GetManifestResourceStream("LogbookPairingWords.txt")
            ?? throw new InvalidOperationException("The pairing words are missing from HomePort.");
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    });

    /// <summary>A public key sent as canonical base64: exactly a P-256 key in uncompressed SubjectPublicKeyInfo, else null.</summary>
    public static byte[]? ReadPublicKey(string text)
    {
        var bytes = new byte[SpkiLength];
        if (text.Length != 124 || !Convert.TryFromBase64String(text, bytes, out var written) || written != SpkiLength ||
            Convert.ToBase64String(bytes) != text || !bytes.AsSpan().StartsWith(P256Prefix))
        {
            return null;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out _);
            return bytes;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static string KeyId(ReadOnlySpan<byte> spki) => Base64Url.EncodeToString(SHA256.HashData(spki).AsSpan(0, 16));

    public static string PairingWords(string homeportId, string source, string sourceUrl, byte[] spki)
    {
        using var buffer = new MemoryStream();
        buffer.Write("logbook/pairing/v1\n"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { Encoding.ASCII.GetBytes(homeportId), Encoding.ASCII.GetBytes(source), Encoding.ASCII.GetBytes(sourceUrl), spki })
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)field.Length);
            buffer.Write(length);
            buffer.Write(field);
        }

        var hash = SHA256.HashData(buffer.ToArray());
        return string.Join(' ', hash.Take(6).Select(b => Words.Value[b]));
    }
}
