using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class IntegrationHttpTests
{
    [Theory]
    [InlineData("plex.lan:32400", "http://plex.lan:32400/")]
    [InlineData("  https://nas.example/speedtest/ ", "https://nas.example/speedtest/")]
    [InlineData("http://10.0.0.5:8080//", "http://10.0.0.5:8080/")]
    [InlineData("", null)]
    [InlineData("ftp://files.lan", null)]
    [InlineData("http://app.lan/?token=x", null)]
    public void Base_urls_are_normalized(string url, string? expected) =>
        Assert.Equal(expected, IntegrationServer.Create(url)?.BaseUri.ToString());

    [Fact]
    public void The_tls_mode_follows_the_settings_and_the_spec_rules()
    {
        Assert.Equal(IntegrationTls.Verify, Mode("https://plex.example", customCa: true));
        Assert.Equal(IntegrationTls.Skip, Mode("https://plex.example", disable: true));
        Assert.Equal(IntegrationTls.Skip, Mode("https://192.168.1.10:32400"));
        Assert.Equal(IntegrationTls.CustomCa, Mode("https://plex.example", useCustom: true, customCa: true));
        Assert.Equal(IntegrationTls.Verify, Mode("https://plex.example", useCustom: true, customCa: false));
        Assert.Equal(IntegrationTls.Verify, Mode("http://plex.lan", disable: true));
    }

    [Fact]
    public void Clients_get_the_base_address_a_bounded_timeout_and_the_user_agent()
    {
        var services = new ServiceCollection();
        services.AddIntegrationClient("demo");
        using var provider = services.BuildServiceProvider();
        var clients = provider.GetRequiredService<IntegrationClients>();

        var typed = clients.Create<DemoClient>("demo", IntegrationServer.Create("demo.lan/sub", timeout: TimeSpan.FromMinutes(30))!);

        Assert.Equal(new Uri("http://demo.lan/sub/"), typed.Http.BaseAddress);
        Assert.Equal(IntegrationHttp.MaxTimeout, typed.Http.Timeout);
        Assert.StartsWith("HomePort/", typed.Http.DefaultRequestHeaders.UserAgent.ToString(), StringComparison.Ordinal);
        Assert.Equal(IntegrationHttp.DefaultTimeout, clients.CreateHttpClient("demo", IntegrationServer.Create("demo.lan")!).Timeout);
    }

    [Fact]
    public void Servers_without_their_own_timeout_get_the_configured_one()
    {
        var services = new ServiceCollection();
        services.AddIntegrationClient("demo");
        services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = TimeSpan.FromSeconds(7));
        using var provider = services.BuildServiceProvider();
        var clients = provider.GetRequiredService<IntegrationClients>();

        Assert.Equal(TimeSpan.FromSeconds(7), clients.CreateHttpClient("demo", IntegrationServer.Create("demo.lan")!).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(3), clients.CreateHttpClient("demo", IntegrationServer.Create("demo.lan", timeout: TimeSpan.FromSeconds(3))!).Timeout);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(600_000)]
    public void Widgets_use_the_fixed_timeout_whatever_their_refresh_interval(int refreshMs)
    {
        const string url = "https://app.example";

        Assert.Null(new HomePort.Integrations.UniFi.UnifiSettings { Url = url, RefreshMs = refreshMs }.Server()!.Timeout);
        Assert.Null(new HomePort.Integrations.QBittorrent.QBittorrentSettings { Url = url, RefreshMs = refreshMs }.Server()!.Timeout);
        Assert.Null(HomePort.Web.Homepage.Widgets.Speedtest.SpeedtestFeed.ServerFor(
            new HomePort.Integrations.Speedtest.SpeedtestSettings { Url = url, RefreshMs = refreshMs })!.Timeout);
    }

    [Fact]
    public void The_custom_ca_trusts_its_own_chain_whatever_the_host_name()
    {
        using var caKey = ECDsa.Create();
        using var ca = CreateCa("CN=Home CA", caKey);
        using var otherKey = ECDsa.Create();
        using var other = CreateCa("CN=Other CA", otherKey);
        using var leaf = CreateLeaf("CN=some-other-name.lan", ca);
        using var stranger = CreateLeaf("CN=plex.lan", other);

        using var server = CreateLeaf("CN=plex.lan", ca, "1.3.6.1.5.5.7.3.1");
        using var clientOnly = CreateLeaf("CN=plex.lan", ca, "1.3.6.1.5.5.7.3.2");

        Assert.True(CustomCertificateAuthority.ValidateChain(leaf, [ca]));
        Assert.True(CustomCertificateAuthority.ValidateChain(server, [ca]));
        Assert.False(CustomCertificateAuthority.ValidateChain(clientOnly, [ca]));
        Assert.False(CustomCertificateAuthority.ValidateChain(stranger, [ca]));

        var parsed = CustomCertificateAuthority.Parse(Encoding.ASCII.GetBytes(CustomCertificateAuthority.ToPem([ca, other])));
        Assert.Equal(2, parsed?.Count);
        Assert.Null(CustomCertificateAuthority.Parse(Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + caKey.ExportPkcs8PrivateKeyPem())));
        Assert.Null(CustomCertificateAuthority.Parse([1, 2, 3]));
    }

    private static IntegrationTls Mode(string url, bool disable = false, bool useCustom = false, bool customCa = false) =>
        IntegrationHttp.TlsFor(IntegrationServer.Create(url, disable, useCustom)!, customCa);

    private static X509Certificate2 CreateCa(string name, ECDsa key)
    {
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateLeaf(string name, X509Certificate2 issuer, string? extendedKeyUsage = null)
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        if (extendedKeyUsage is not null)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(extendedKeyUsage)], false));
        }
        return request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
    }

    internal sealed class DemoClient(HttpClient http)
    {
        public HttpClient Http { get; } = http;
    }
}
