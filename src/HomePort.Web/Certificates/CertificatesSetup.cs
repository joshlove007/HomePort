using HomePort.Web.AdminApi;

namespace HomePort.Web.Certificates;

/// <summary>
/// HomePort's own certificates (docs/certificates.md): kept and managed on <c>Components/Admin/CertificatesPage.razor</c>.
/// <see cref="Https.EdgeCertificates"/> serves them.
/// </summary>
internal static class CertificatesSetup
{
    private static readonly object Capability = new { features = new[] { "requests" }, kinds = new[] { CertificateTrust.Public } };

    public static void AddHomePortCertificates(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<CertificateFiles>();
        builder.Services.AddSingleton(new CertificateRoots(null));
        builder.Services.AddSingleton(new CapabilityFamily("certificates", services =>
            services.GetRequiredService<CertificateFiles>().CanWrite() ? Capability : null));
        builder.Services.AddSingleton<CertificateUploads>();
        builder.Services.AddSingleton<CertificateHousekeeping>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CertificateHousekeeping>());
    }
}

/// <summary>Which authorities HomePort trusts.</summary>
/// <param name="Only">The authorities a chain sent through the API may lead to; null for those this system trusts. Only tests set it.</param>
internal sealed record CertificateRoots(System.Security.Cryptography.X509Certificates.X509Certificate2Collection? Only);
