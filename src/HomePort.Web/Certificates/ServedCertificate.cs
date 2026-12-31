using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HomePort.Web.Certificates;

/// <summary>A certificate with its key, opened for TLS (<see cref="CertificateFiles.Open"/>).</summary>
/// <param name="Facts">What the certificate itself says.</param>
internal sealed record ServedCertificate(CertificateVersion Facts, SslStreamCertificateContext Context)
{
    public const int MadeUpDays = 365;

    /// <summary>
    /// A certificate nobody signed, with a key that only ever exists in memory: for a name without a usable one, so a browser
    /// shows its warning instead of an error nobody can get past, and for the server's own address.
    /// </summary>
    public static SslStreamCertificateContext MakeUp(string? name, IPAddress? address, DateTime now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HomePort", key, HashAlgorithmName.SHA256);
        var alternatives = new SubjectAlternativeNameBuilder();
        if (name is not null)
        {
            alternatives.AddDnsName(name);
        }

        if (address is not null)
        {
            alternatives.AddIpAddress(address);
        }

        if (name is not null || address is not null)
        {
            request.CertificateExtensions.Add(alternatives.Build());
        }

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var from = new DateTimeOffset(now, TimeSpan.Zero);
        using var made = request.CreateSelfSigned(from.AddDays(-1), from.AddDays(MadeUpDays));
        return ContextOf(made, []);
    }

    /// <summary>
    /// The context for <paramref name="certificate"/>, which has its key. Nothing is ever downloaded. Windows (development only)
    /// can't use a key that's only in memory, and would put the intermediates in the user's certificate store, so there it
    /// gets a copy of its own and no intermediates.
    /// </summary>
    internal static SslStreamCertificateContext ContextOf(X509Certificate2 certificate, X509Certificate2Collection intermediates)
    {
        var exported = certificate.Export(X509ContentType.Pfx);
        try
        {
            return OperatingSystem.IsWindows()
                ? SslStreamCertificateContext.Create(X509CertificateLoader.LoadPkcs12(exported, null), null, offline: true)
                : SslStreamCertificateContext.Create(X509CertificateLoader.LoadPkcs12(exported, null, X509KeyStorageFlags.EphemeralKeySet), intermediates, offline: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exported);
        }
    }
}
