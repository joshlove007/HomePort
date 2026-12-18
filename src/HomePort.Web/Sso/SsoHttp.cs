using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.Seerr;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Sso;

/// <summary>
/// The HTTP clients for Jellyfin and Seerr, from the shared integration plumbing (<see cref="IntegrationHttp"/>): no
/// redirects, no shared cookie jar, HomePort's User-Agent, and each app's TLS choice (verify, trust the uploaded CA with
/// <c>UseCustomCertificate</c>, or skip with <c>DisableCertCheck</c>). Two things differ from the shared defaults: a
/// smaller response limit, since sign-in answers are small, and a stricter TLS policy (<see cref="TlsFor"/>), since
/// these clients send people's passwords.
/// </summary>
internal static class SsoHttp
{
    public const string Jellyfin = "sso.jellyfin";
    public const string Seerr = "sso.seerr";

    public static void AddSsoHttpClients(this IServiceCollection services)
    {
        services.AddIntegrationClient(Jellyfin);
        services.AddIntegrationClient(Seerr);
    }

    public static JellyfinClient JellyfinFor(IServiceProvider services, JellyfinSsoSettings settings) =>
        new(Create(services, Jellyfin, JellyfinClient.App, settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate, JellyfinClient.Timeout, JellyfinClient.MaxResponseBytes));

    public static SeerrClient SeerrFor(IServiceProvider services, SeerrSsoSettings settings) =>
        new(Create(services, Seerr, SeerrClient.App, settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate, SeerrClient.Timeout, SeerrClient.MaxResponseBytes));

    /// <summary>
    /// Certificates are always checked unless the admin turned the check off for the app: against the uploaded CA with
    /// <c>UseCustomCertificate</c> (once one is uploaded), otherwise against the system's roots. Unlike
    /// <see cref="IntegrationHttp.TlsFor"/>, an https URL with an IP address is checked too, so its certificate must
    /// name that address.
    /// </summary>
    internal static IntegrationTls TlsFor(IntegrationServer server, bool customCaAvailable) =>
        server.BaseUri.Scheme != Uri.UriSchemeHttps ? IntegrationTls.Verify
        : server.DisableCertCheck ? IntegrationTls.Skip
        : server.UseCustomCertificate && customCaAvailable ? IntegrationTls.CustomCa
        : IntegrationTls.Verify;

    private static HttpClient Create(
        IServiceProvider services, string name, string app, string url, bool disableCertCheck, bool useCustomCertificate, TimeSpan timeout, int maxResponseBytes)
    {
        var server = IntegrationServer.Create(url, disableCertCheck, useCustomCertificate, timeout)
            ?? throw new IntegrationException($"The {app} URL isn't a usable http(s) address.");
        var tls = TlsFor(server, services.GetRequiredService<CustomCertificateAuthority>().IsAvailable);
        var http = services.GetRequiredService<IntegrationClients>().CreateHttpClient(name, server, tls);
        http.MaxResponseContentBufferSize = maxResponseBytes;
        return http;
    }
}
