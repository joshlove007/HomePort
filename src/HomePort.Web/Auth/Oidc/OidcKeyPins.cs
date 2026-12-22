using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace HomePort.Web.Auth.Oidc;

/// <summary>One of the provider's published signing keys, as the admin page shows it. <see cref="Thumbprint"/> is null for a key HomePort can't pin.</summary>
internal sealed record OidcPublishedKey(string? KeyId, string? Algorithm, string? KeyType, string? Thumbprint);

/// <summary>
/// Signing-key pinning: an admin lists the RFC 7638 thumbprints (SHA-256, base64url) of the keys a provider signs with,
/// and HomePort then only checks signatures with those keys, whatever the provider's key list says. A thumbprint is
/// always computed from the key material that would check the signature (a certificate's own key, not the <c>n</c> and
/// <c>e</c> written next to it), so a key list can't pair a pinned key's numbers with a key of its own.
/// </summary>
internal static class OidcKeyPins
{
    /// <summary>The keys signatures may be checked with: all of them without pins, else only the pinned ones.</summary>
    public static IList<SecurityKey> Filter(IList<SecurityKey> keys, IReadOnlyCollection<string> pins)
    {
        var pinned = Normalize(pins);
        return pinned.Count == 0 ? keys : [.. keys.Where(key => Thumbprint(key) is { } thumbprint && pinned.Contains(thumbprint, StringComparer.Ordinal))];
    }

    /// <summary>The most keys one provider can have pinned.</summary>
    public const int MaxPins = 20;

    /// <summary>Whether <paramref name="pin"/> (normalized) looks like a SHA-256 thumbprint: 32 bytes are 43 base64url characters.</summary>
    public static bool IsWellFormed(string pin) => pin.Length == 43 && pin.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Trimmed, without base64 padding, without blanks or repeats.</summary>
    public static List<string> Normalize(IEnumerable<string>? pins) =>
        [.. (pins ?? []).Select(pin => pin.Trim().TrimEnd('=')).Where(pin => pin.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>The signing keys a JWKS document lists (keys for encryption only are left out).</summary>
    public static IReadOnlyList<OidcPublishedKey> Describe(string jwks) =>
        [.. new JsonWebKeySet(jwks).Keys
            .Where(key => string.IsNullOrEmpty(key.Use) || key.Use == JsonWebKeyUseNames.Sig)
            .Select(key => new OidcPublishedKey(key.Kid, key.Alg, key.Kty, Thumbprint(key)))];

    /// <summary>
    /// The RFC 7638 SHA-256 thumbprint (base64url) of the public key that checks signatures, or null for a kind of key
    /// HomePort can't pin. A JWK carrying both numbers and a certificate only counts when both are the same key.
    /// </summary>
    public static string? Thumbprint(SecurityKey key)
    {
        try
        {
            return key switch
            {
                RsaSecurityKey rsa => Rsa(rsa.Rsa?.ExportParameters(false) ?? rsa.Parameters),
                ECDsaSecurityKey ec => Ec(ec.ECDsa.ExportParameters(false)),
                X509SecurityKey x509 => Certificate(x509.Certificate),
                JsonWebKey jwk => Jwk(jwk),
                _ => null,
            };
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Jwk(JsonWebKey jwk)
    {
        string? fromNumbers = jwk.Kty switch
        {
            JsonWebAlgorithmsKeyTypes.RSA when !string.IsNullOrEmpty(jwk.N) && !string.IsNullOrEmpty(jwk.E) =>
                Rsa(new RSAParameters { Modulus = Base64Url.DecodeFromChars(jwk.N), Exponent = Base64Url.DecodeFromChars(jwk.E) }),
            JsonWebAlgorithmsKeyTypes.EllipticCurve when !string.IsNullOrEmpty(jwk.X) && !string.IsNullOrEmpty(jwk.Y) && !string.IsNullOrEmpty(jwk.Crv) =>
                Thumbprint($$"""{"crv":"{{jwk.Crv}}","kty":"EC","x":"{{Base64Url.EncodeToString(Base64Url.DecodeFromChars(jwk.X))}}","y":"{{Base64Url.EncodeToString(Base64Url.DecodeFromChars(jwk.Y))}}"}"""),
            _ => null,
        };
        string? fromCertificate = null;
        if (jwk.X5c.Count > 0)
        {
            using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(jwk.X5c[0]));
            fromCertificate = Certificate(certificate);
        }

        return (fromNumbers, fromCertificate) switch
        {
            ({ } numbers, null) => numbers,
            (null, { } certificateKey) => certificateKey,
            ({ } numbers, { } certificateKey) when numbers == certificateKey => numbers,
            _ => null,
        };
    }

    private static string? Certificate(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return Rsa(rsa.ExportParameters(false));
        }

        using var ec = certificate.GetECDsaPublicKey();
        return ec is null ? null : Ec(ec.ExportParameters(false));
    }

    // RFC 7638 §3.2: the required members only, in lexicographic order, no whitespace; RFC 7518 integers without leading zeros.
    private static string? Rsa(RSAParameters parameters) =>
        parameters.Modulus is { Length: > 0 } modulus && parameters.Exponent is { Length: > 0 } exponent
            ? Thumbprint($$"""{"e":"{{Unsigned(exponent)}}","kty":"RSA","n":"{{Unsigned(modulus)}}"}""")
            : null;

    private static string? Ec(ECParameters parameters) =>
        CurveName(parameters.Curve) is { } curve && parameters.Q.X is { } x && parameters.Q.Y is { } y
            ? Thumbprint($$"""{"crv":"{{curve}}","kty":"EC","x":"{{Base64Url.EncodeToString(x)}}","y":"{{Base64Url.EncodeToString(y)}}"}""")
            : null;

    private static string? CurveName(ECCurve curve) => curve.Oid?.Value switch
    {
        "1.2.840.10045.3.1.7" => "P-256",
        "1.3.132.0.34" => "P-384",
        "1.3.132.0.35" => "P-521",
        _ => curve.Oid?.FriendlyName switch
        {
            "nistP256" or "ECDSA_P256" => "P-256",
            "nistP384" or "ECDSA_P384" => "P-384",
            "nistP521" or "ECDSA_P521" => "P-521",
            _ => null,
        },
    };

    private static string Unsigned(byte[] value)
    {
        var start = 0;
        while (start < value.Length - 1 && value[start] == 0)
        {
            start++;
        }

        return Base64Url.EncodeToString(value.AsSpan(start));
    }

    private static string Thumbprint(string canonicalJson) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
}
