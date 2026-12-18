using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.Seerr;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Sso;

/// <summary>
/// The HTTP clients for Jellyfin and Seerr, from <see cref="IHttpClientFactory"/>. Each app has a second client that
/// accepts any TLS certificate, used only when an admin turned the certificate check off for it. None follows
/// redirects or keeps cookies: every answer is read as the app sent it.
/// </summary>
internal static class SsoHttp
{
    public const string Jellyfin = "sso.jellyfin";
    public const string JellyfinInsecure = "sso.jellyfin.insecure";
    public const string Seerr = "sso.seerr";
    public const string SeerrInsecure = "sso.seerr.insecure";

    public static void AddSsoHttpClients(this IServiceCollection services)
    {
        Add(services, Jellyfin, JellyfinClient.Timeout, JellyfinClient.MaxResponseBytes, insecure: false);
        Add(services, JellyfinInsecure, JellyfinClient.Timeout, JellyfinClient.MaxResponseBytes, insecure: true);
        Add(services, Seerr, SeerrClient.Timeout, SeerrClient.MaxResponseBytes, insecure: false);
        Add(services, SeerrInsecure, SeerrClient.Timeout, SeerrClient.MaxResponseBytes, insecure: true);
    }

    public static JellyfinClient JellyfinFor(IServiceProvider services, JellyfinSsoSettings settings) =>
        new(services.GetRequiredService<IHttpClientFactory>().CreateClient(settings.DisableCertCheck ? JellyfinInsecure : Jellyfin));

    public static SeerrClient SeerrFor(IServiceProvider services, SeerrSsoSettings settings) =>
        new(services.GetRequiredService<IHttpClientFactory>().CreateClient(settings.DisableCertCheck ? SeerrInsecure : Seerr));

    private static void Add(IServiceCollection services, string name, TimeSpan timeout, int maxResponseBytes, bool insecure) =>
        services.AddHttpClient(name, client =>
            {
                client.Timeout = timeout;
                client.MaxResponseContentBufferSize = maxResponseBytes;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
                if (insecure)
                {
                    // The admin chose this for an app with a self-signed certificate (jellyfinDisableCertCheck and the like).
#pragma warning disable CA5359
                    handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
                }

                return handler;
            });
}
