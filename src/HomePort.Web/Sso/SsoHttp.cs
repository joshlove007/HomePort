using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.Seerr;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Sso;

/// <summary>
/// The HTTP clients for Jellyfin and Seerr, from the shared integration plumbing (<see cref="IntegrationHttp"/>): no
/// redirects, no shared cookie jar, HomePort's User-Agent, and each app's TLS choice (verify, trust the uploaded CA with
/// <c>UseCustomCertificate</c>, or skip with <c>DisableCertCheck</c>). The only thing added here is a smaller response
/// limit than the shared one, since sign-in answers are small.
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

    private static HttpClient Create(
        IServiceProvider services, string name, string app, string url, bool disableCertCheck, bool useCustomCertificate, TimeSpan timeout, int maxResponseBytes)
    {
        var server = IntegrationServer.Create(url, disableCertCheck, useCustomCertificate, timeout)
            ?? throw new IntegrationException($"The {app} URL isn't a usable http(s) address.");
        var http = services.GetRequiredService<IntegrationClients>().CreateHttpClient(name, server);
        http.MaxResponseContentBufferSize = maxResponseBytes;
        return http;
    }
}
