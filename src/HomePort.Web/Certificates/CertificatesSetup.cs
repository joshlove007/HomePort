namespace HomePort.Web.Certificates;

/// <summary>
/// HomePort's own certificates (docs/certificates.md): kept and managed on <c>Components/Admin/CertificatesPage.razor</c>.
/// Nothing serves them yet.
/// </summary>
internal static class CertificatesSetup
{
    public static void AddHomePortCertificates(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<CertificateFiles>();
        builder.Services.AddSingleton<CertificateUploads>();
        builder.Services.AddSingleton<CertificateHousekeeping>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CertificateHousekeeping>());
    }
}
