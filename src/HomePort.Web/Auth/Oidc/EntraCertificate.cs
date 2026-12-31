using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The certificate HomePort signs in to Microsoft Entra ID with instead of a client secret (docs/design.md, "Secrets").
/// HomePort makes it itself and keeps it in <c>&lt;DataPath&gt;/keys</c>, encrypted with the Data Protection keys next
/// to it. Only the public part (<see cref="PublicCertificate"/>) ever leaves HomePort: an admin uploads it to the app
/// registration.
/// </summary>
internal sealed class EntraCertificate(HomePortOptions options, IDataProtectionProvider protection, TimeProvider time)
{
    public static readonly string FileName = IdentityProtectionNames.HomePort.EntraCertificateFileName;

    private static readonly TimeSpan ValidFor = TimeSpan.FromDays(730);

    /// <summary>The Data Protection purpose of the certificate file (a restore re-protects it with it).</summary>
    public static readonly string Purpose = IdentityProtectionNames.HomePort.EntraCertificatePurpose;

    private readonly IDataProtector _protector = protection.CreateProtector(Purpose);
    private readonly Lock _lock = new();
    private X509Certificate2? _current;

    private string FilePath => Path.Combine(options.ResolvedDataPath, "keys", FileName);

    /// <summary>The certificate with its private key, or null when none was made yet.</summary>
    public X509Certificate2? Current
    {
        get
        {
            lock (_lock)
            {
                if (_current is null && File.Exists(FilePath))
                {
                    try
                    {
                        var pfx = _protector.Unprotect(File.ReadAllBytes(FilePath));
                        _current = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
                    }
                    catch (CryptographicException)
                    {
                        // The Data Protection keys were replaced; an admin makes a new certificate.
                        return null;
                    }
                }

                return _current;
            }
        }
    }

    /// <summary>Makes a new self-signed certificate and replaces the old one. The new public part has to be uploaded to Entra.</summary>
    public X509Certificate2 Create()
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=HomePort Entra ID sign-in", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = time.GetUtcNow();
        using var created = request.CreateSelfSigned(now.AddDays(-1), now + ValidFor);
        var pfx = created.Export(X509ContentType.Pkcs12);

        lock (_lock)
        {
            var folder = PrivateDirectory.Ensure(Path.GetDirectoryName(FilePath)!);
            var path = Path.Combine(folder.FullName, FileName);
            File.WriteAllBytes(path, _protector.Protect(pfx));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            _current = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
            return _current;
        }
    }

    /// <summary>The public certificate (DER, a <c>.cer</c> file) to upload to the app registration.</summary>
    public static byte[] PublicCertificate(X509Certificate2 certificate) => certificate.Export(X509ContentType.Cert);

    /// <summary>
    /// A signed JWT that proves HomePort is the app (<c>private_key_jwt</c>), in the format Microsoft documents for
    /// certificate credentials: PS256 with the certificate's SHA-256 thumbprint in <c>x5t#S256</c>, valid 10 minutes.
    /// </summary>
    public string CreateClientAssertion(X509Certificate2 certificate, string clientId, string tokenEndpoint)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var header = new Dictionary<string, object>
        {
            ["alg"] = "PS256",
            ["typ"] = "JWT",
            ["x5t#S256"] = Base64Url.EncodeToString(SHA256.HashData(certificate.RawData)),
        };
        var payload = new Dictionary<string, object>
        {
            ["aud"] = tokenEndpoint,
            ["iss"] = clientId,
            ["sub"] = clientId,
            ["jti"] = Guid.NewGuid().ToString(),
            ["nbf"] = now,
            ["iat"] = now,
            ["exp"] = now + 600,
        };

        var signingInput = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(header)) + "." +
                           Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        using var key = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("The Entra certificate has no private key.");
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }
}
