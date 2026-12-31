using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HomePort.Tests.Certificates;

/// <summary>Certificates made up for a test: an authority with an intermediate, and what they sign. Never in a certificate store.</summary>
internal sealed class MadeCertificates : IDisposable
{
    private readonly ECDsa _rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _middleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public MadeCertificates()
    {
        Root = Authority("CN=Example Root", _rootKey).CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow.AddYears(5));
        using var signed = Authority("CN=Example Intermediate", _middleKey).Create(Root, DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(4), Serial());
        Intermediate = signed.CopyWithPrivateKey(_middleKey);
    }

    public X509Certificate2 Root { get; }

    public X509Certificate2 Intermediate { get; }

    /// <summary>A certificate for <paramref name="names"/> with its key, valid from yesterday.</summary>
    public X509Certificate2 Leaf(string[] names, int days = 90, AsymmetricAlgorithm? key = null, string usage = "1.3.6.1.5.5.7.3.1", int startsIn = -1, X509Certificate2? signer = null)
    {
        key ??= ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = key switch
        {
            RSA rsa => new CertificateRequest("CN=example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            ECDsa ecdsa => new CertificateRequest("CN=example", ecdsa, HashAlgorithmName.SHA256),
            _ => throw new ArgumentException("RSA or ECDSA", nameof(key)),
        };
        Describe(request, names, usage);
        using var signed = Sign(request, startsIn, days, signer);
        return key is RSA own ? signed.CopyWithPrivateKey(own) : signed.CopyWithPrivateKey((ECDsa)key);
    }

    /// <summary>What an authority sends back for a signing request, PEM, with the intermediate.</summary>
    public string Answer(string csr, string[]? names = null, int startsIn = -1, int days = 90, Action<SubjectAlternativeNameBuilder>? more = null)
    {
        var request = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        if (names is not null)
        {
            request.CertificateExtensions.Clear();
            Describe(request, names, "1.3.6.1.5.5.7.3.1", more);
        }

        using var signed = Sign(request, startsIn, days);
        return signed.ExportCertificatePem() + "\n" + Intermediate.ExportCertificatePem() + "\n";
    }

    /// <summary>
    /// Another way from <see cref="Intermediate"/>'s key to the root, over one more certificate, as authorities offer next to
    /// the short one: PEM, to go after the certificate in the place of the intermediate.
    /// </summary>
    public string LongWay()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (from, to) = (DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var bridge = Authority("CN=Example Bridge", key).Create(Root, from, to, Serial());
        using var middle = Authority("CN=Example Intermediate", _middleKey).Create(bridge.SubjectName, X509SignatureGenerator.CreateForECDsa(key), from, to, Serial());
        return middle.ExportCertificatePem() + "\n" + bridge.ExportCertificatePem() + "\n";
    }

    public static string KeyPem(X509Certificate2 certificate)
    {
        using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
        return key!.ExportPkcs8PrivateKeyPem() + "\n";
    }

    public static byte[] Bytes(params string[] pem) => Encoding.ASCII.GetBytes(string.Concat(pem.Select(p => p + "\n")));

    /// <summary>
    /// Pieces of a P-256 key's secret number as PEM has it: any of them in a file, log or page means the key leaked. The rest
    /// of the PEM isn't secret: the start is the same for every such key, and the end is the public key, which is in the
    /// certificate too.
    /// </summary>
    public static IReadOnlyList<string> Traces(string keyPem)
    {
        var body = string.Concat(keyPem.Split('\n').Where(line => !line.StartsWith('-')).Select(line => line.Trim()));
        // The number is bytes 36 to 67.
        return [body.Substring(48, 20), body.Substring(68, 20)];
    }

    public void Dispose()
    {
        Root.Dispose();
        Intermediate.Dispose();
        _rootKey.Dispose();
        _middleKey.Dispose();
    }

    private static CertificateRequest Authority(string name, ECDsa key)
    {
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request;
    }

    private static void Describe(CertificateRequest request, string[] names, string usage, Action<SubjectAlternativeNameBuilder>? more = null)
    {
        if (names.Length > 0 || more is not null)
        {
            var alternatives = new SubjectAlternativeNameBuilder();
            foreach (var name in names)
            {
                alternatives.AddDnsName(name);
            }

            more?.Invoke(alternatives);
            request.CertificateExtensions.Add(alternatives.Build());
        }

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
    }

    /// <summary>One more intermediate with a key of its own, signed by <paramref name="signer"/> (or by some authority that isn't here).</summary>
    public static X509Certificate2 Authority(string name, X509Certificate2? signer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signerKey = signer?.GetECDsaPrivateKey() ?? ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signed = Authority(name, key).Create(signer?.SubjectName ?? new X500DistinguishedName("CN=Example Far Away"),
            X509SignatureGenerator.CreateForECDsa(signerKey), DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1), Serial());
        return signed.CopyWithPrivateKey(key);
    }

    private X509Certificate2 Sign(CertificateRequest request, int startsIn, int days, X509Certificate2? signer = null)
    {
        using var key = signer?.GetECDsaPrivateKey();
        return request.Create((signer ?? Intermediate).SubjectName, X509SignatureGenerator.CreateForECDsa(key ?? _middleKey),
            DateTimeOffset.UtcNow.AddDays(startsIn), DateTimeOffset.UtcNow.AddDays(days), Serial());
    }

    private static byte[] Serial() => RandomNumberGenerator.GetBytes(12);
}
