using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Options;

namespace HomePort.Integrations;

/// <summary>
/// The uploaded CA certificate(s) that apps with <c>UseCustomCertificate</c> are checked against. Like the spec says,
/// only the chain is checked, not the host name, so a self-signed app certificate can be trusted by uploading it.
/// The file is re-read when it changes.
/// </summary>
public sealed class CustomCertificateAuthority(IOptions<IntegrationHttpOptions> options)
{
    /// <summary>The "TLS Web Server Authentication" extended key usage.</summary>
    public const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Largest certificate file accepted, PEM or DER.</summary>
    public const int MaxFileBytes = 64 * 1024;

    private readonly Lock _lock = new();
    private (DateTime Written, X509Certificate2Collection Certificates)? _cached;

    /// <summary>True when a CA file is configured and holds at least one certificate.</summary>
    public bool IsAvailable => Load() is { Count: > 0 };

    /// <summary>The TLS callback for <see cref="IntegrationTls.CustomCa"/>: does the server's certificate chain up to the uploaded CA?</summary>
    public bool Validate(X509Certificate? certificate, X509Chain? presented)
    {
        if (certificate is null || Load() is not { Count: > 0 } roots)
        {
            return false;
        }

        var leaf = certificate as X509Certificate2;
        using var copy = leaf is null ? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()) : null;
        return ValidateChain(leaf ?? copy!, roots, presented?.ChainElements.Select(element => element.Certificate));
    }

    /// <summary>True when <paramref name="leaf"/> chains up to one of <paramref name="roots"/> (and only those), host name not checked.</summary>
    public static bool ValidateChain(X509Certificate2 leaf, X509Certificate2Collection roots, IEnumerable<X509Certificate2>? intermediates = null)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        ArgumentNullException.ThrowIfNull(roots);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        // Home-made CAs rarely publish revocation lists.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        // The host name isn't checked, but the certificate must still be one for a TLS server.
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        foreach (var intermediate in intermediates ?? [])
        {
            chain.ChainPolicy.ExtraStore.Add(intermediate);
        }

        return chain.Build(leaf);
    }

    /// <summary>
    /// The certificates in an uploaded file (PEM with one or more certificates, or a single DER certificate), or null
    /// when it holds none or also holds a private key (never wanted here, so never stored).
    /// </summary>
    public static X509Certificate2Collection? Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is 0 or > MaxFileBytes)
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(bytes);
        if (text.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return null;
        }

        var certificates = new X509Certificate2Collection();
        try
        {
            if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
            {
                certificates.ImportFromPem(text);
            }
            else
            {
                certificates.Add(X509CertificateLoader.LoadCertificate(bytes));
            }
        }
        catch (CryptographicException)
        {
            return null;
        }

        return certificates.Count > 0 ? certificates : null;
    }

    /// <summary>The certificates as PEM text, the form the CA file is stored in.</summary>
    public static string ToPem(X509Certificate2Collection certificates) =>
        string.Join('\n', certificates.Select(certificate => certificate.ExportCertificatePem())) + "\n";

    private X509Certificate2Collection? Load()
    {
        var path = options.Value.CustomCaPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        lock (_lock)
        {
            try
            {
                var written = File.GetLastWriteTimeUtc(path);
                if (_cached is not { } cached || cached.Written != written)
                {
                    _cached = (written, Parse(File.ReadAllBytes(path)) ?? []);
                }

                return _cached.Value.Certificates;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
}
