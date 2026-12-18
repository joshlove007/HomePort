using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace HomePort.Integrations;

/// <summary>
/// Makes the HTTP client for one call to an app, with the TLS mode, base address and timeout its settings ask for.
/// Resolve it from the request's services (it's transient) so typed clients get scoped dependencies too.
/// </summary>
public sealed class IntegrationClients(IHttpClientFactory factory, IServiceProvider services, CustomCertificateAuthority authority)
{
    /// <summary>A typed client (its constructor takes an <see cref="HttpClient"/>) for the app registered as <paramref name="name"/>.</summary>
    public TClient Create<TClient>(string name, IntegrationServer server) =>
        services.GetRequiredService<ITypedHttpClientFactory<TClient>>().CreateClient(CreateHttpClient(name, server));

    /// <summary>A plain client for the app registered as <paramref name="name"/>, based at <see cref="IntegrationServer.BaseUri"/>.</summary>
    public HttpClient CreateHttpClient(string name, IntegrationServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var http = factory.CreateClient(IntegrationHttp.ClientName(name, IntegrationHttp.TlsFor(server, authority.IsAvailable)));
        http.BaseAddress = server.BaseUri;
        http.Timeout = IntegrationHttp.ClampTimeout(server.Timeout);
        http.MaxResponseContentBufferSize = IntegrationHttp.MaxResponseBytes;
        return http;
    }
}
