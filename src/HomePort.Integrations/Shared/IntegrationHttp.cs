using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Integrations;

/// <summary>How a connection's TLS certificate is checked.</summary>
public enum IntegrationTls
{
    /// <summary>The system's trusted roots and the host name, as usual.</summary>
    Verify,

    /// <summary>Only the uploaded CA, host name not checked (the <c>UseCustomCertificate</c> setting).</summary>
    CustomCa,

    /// <summary>No check at all (the <c>DisableCertCheck</c> setting).</summary>
    Skip,
}

/// <summary>
/// Shared plumbing for the typed clients of homepage integrations: a 5 second connect timeout, a whole-request timeout,
/// HomePort's User-Agent, no shared cookie jar, and the per-app TLS choices. Register a client from the widget's setup:
/// <c>services.AddIntegrationClient("speedtest")</c>; create a typed client per call with
/// <see cref="IntegrationClients.Create{TClient}"/>.
/// </summary>
public static class IntegrationHttp
{
    public const string UserAgentProduct = "HomePort";

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Largest response body read into memory (GetStringAsync, ReadAsByteArrayAsync...), so a broken app can't exhaust it.</summary>
    public const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Registers the HTTP clients for the app called <paramref name="name"/>; any typed client whose constructor takes
    /// an <see cref="HttpClient"/> can then be made with <see cref="IntegrationClients.Create{TClient}"/>. There is one
    /// named client per <see cref="IntegrationTls"/> mode, so a connection opened without verification is never reused
    /// for a request that needs it. Redirects aren't followed unless asked for: a redirect to another host would
    /// otherwise carry API-key headers along.
    /// </summary>
    public static IServiceCollection AddIntegrationClient(this IServiceCollection services, string name, bool followRedirects = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        services.AddIntegrationHttp();
        foreach (var tls in Enum.GetValues<IntegrationTls>())
        {
            services.AddHttpClient(ClientName(name, tls))
                .ConfigureHttpClient(http => http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent))
                .ConfigurePrimaryHttpMessageHandler(provider => CreateHandler(tls, provider.GetRequiredService<CustomCertificateAuthority>(), followRedirects));
        }

        return services;
    }

    /// <summary>The shared services alone (idempotent). <see cref="AddIntegrationClient"/> calls it.</summary>
    public static IServiceCollection AddIntegrationHttp(this IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddOptions<IntegrationHttpOptions>();
        services.TryAddSingleton<CustomCertificateAuthority>();
        services.TryAddTransient<IntegrationClients>();
        return services;
    }

    internal static string UserAgent { get; } =
        $"{UserAgentProduct}/{typeof(IntegrationHttp).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";

    internal static string ClientName(string name, IntegrationTls tls) => $"homeport.integration.{name}.{tls}";

    /// <summary>
    /// Which check a server gets. As the spec describes, an https URL with a literal IPv4 host is never verified (such
    /// a certificate can't be issued for a name anyway), and the custom CA only applies once one is uploaded.
    /// </summary>
    public static IntegrationTls TlsFor(IntegrationServer server, bool customCaAvailable) =>
        server.BaseUri.Scheme != Uri.UriSchemeHttps ? IntegrationTls.Verify
        : server.DisableCertCheck || server.BaseUri.HostNameType == UriHostNameType.IPv4 ? IntegrationTls.Skip
        : server.UseCustomCertificate && customCaAvailable ? IntegrationTls.CustomCa
        : IntegrationTls.Verify;

    internal static TimeSpan ClampTimeout(TimeSpan? timeout) =>
        timeout is not { } value ? DefaultTimeout
        : value < MinTimeout ? MinTimeout
        : value > MaxTimeout ? MaxTimeout
        : value;

    private static SocketsHttpHandler CreateHandler(IntegrationTls tls, CustomCertificateAuthority authority, bool followRedirects)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All,
            // Clients send the session cookies they need themselves; a shared jar would mix apps and users.
            UseCookies = false,
            AllowAutoRedirect = followRedirects,
        };

#pragma warning disable CA5359 // Skip is only used when the admin turned verification off for this app (DisableCertCheck).
        handler.SslOptions.RemoteCertificateValidationCallback = tls switch
        {
            IntegrationTls.Skip => SkipValidation,
            IntegrationTls.CustomCa => (_, certificate, chain, _) => authority.Validate(certificate, chain),
            _ => null,
        };
#pragma warning restore CA5359
        return handler;
    }

    private static bool SkipValidation(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) => true;
}

/// <summary>Bootstrap options for <see cref="IntegrationHttp"/>.</summary>
public sealed class IntegrationHttpOptions
{
    /// <summary>The uploaded CA certificate(s) as a PEM file; trusted for apps with <c>UseCustomCertificate</c>.</summary>
    public string? CustomCaPath { get; set; }

    /// <summary>
    /// The request timeout for servers that don't ask for their own (<see cref="IntegrationServer.Timeout"/>); the
    /// widgets all use it. Kept within <see cref="IntegrationHttp.MinTimeout"/> and <see cref="IntegrationHttp.MaxTimeout"/>.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = IntegrationHttp.DefaultTimeout;
}
