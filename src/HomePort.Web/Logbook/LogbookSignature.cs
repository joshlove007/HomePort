using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace HomePort.Web.Logbook;

/// <summary>A <c>Logbook-Signature</c> header (docs/logbook-events.md §2.3).</summary>
internal sealed record LogbookSignature(string KeyId, string Text, byte[] Value)
{
    public const string Header = "Logbook-Signature";

    /// <summary>The one well-formed header, both values in canonical base64url; else null.</summary>
    public static LogbookSignature? Read(IHeaderDictionary headers)
    {
        if (headers[Header] is not [{ } value] || Form().Match(value.Trim()) is not { Success: true } match ||
            Decode(match.Groups["keyid"].Value) is not { Length: 16 } || Decode(match.Groups["sig"].Value) is not { Length: 64 } signature)
        {
            return null;
        }

        return new LogbookSignature(match.Groups["keyid"].Value, match.Groups["sig"].Value, signature);
    }

    /// <summary>Whether <paramref name="key"/> (SubjectPublicKeyInfo) signed <paramref name="tag"/> and the body.</summary>
    public bool Verifies(byte[] key, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> body)
    {
        var signed = new byte[tag.Length + body.Length];
        tag.CopyTo(signed);
        body.CopyTo(signed.AsSpan(tag.Length));
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(key, out _);
        return ecdsa.VerifyData(signed, Value, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static byte[]? Decode(string text)
    {
        var bytes = new byte[Base64Url.GetMaxDecodedLength(text.Length)];
        if (Base64Url.DecodeFromChars(text, bytes, out _, out var written) != System.Buffers.OperationStatus.Done)
        {
            return null;
        }

        var decoded = bytes[..written];
        return Base64Url.EncodeToString(decoded) == text ? decoded : null;
    }

    private static Regex Form() => SignatureForm.Value;

    private static readonly Lazy<Regex> SignatureForm = new(() => new Regex(
        "^keyid=\"(?<keyid>[A-Za-z0-9_-]{22})\", sig=\"(?<sig>[A-Za-z0-9_-]{86})\"\\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
}
