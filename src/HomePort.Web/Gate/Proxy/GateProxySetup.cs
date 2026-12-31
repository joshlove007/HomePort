using HomePort.Web.Auth;
using Yarp.ReverseProxy.Forwarder;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The built-in gate (docs/gate.md): HomePort proxies the hosts on Admin > Gate to their apps with Microsoft's YARP,
/// deciding access from the HomePort session in-process. Off until an admin turns on <c>gate.proxyEnabled</c>.
/// </summary>
internal static class GateProxySetup
{
    public static void AddHomePortGate(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        // YARP logs every proxied URL (query strings included, which can hold an app's API key) at Information.
        builder.Logging.AddFilter("Yarp", LogLevel.Warning);
        services.AddReverseProxy().LoadFromMemory([], []).AddTransforms<GateTransforms>();
        services.AddSingleton<IForwarderHttpClientFactory, GateHttpClientFactory>();
        services.AddSingleton<GateLoad>();
        services.AddSingleton<Yarp.ReverseProxy.Configuration.IConfigChangeListener>(provider => provider.GetRequiredService<GateLoad>());
        services.AddSingleton<GateConfig>();
        services.AddSingleton<GateDenials>();
        services.AddSingleton<GateSignInLoops>();
        services.AddSingleton<GateResponseIssues>();
        services.AddSingleton<GateAppCookies>();
        services.AddSingleton<GateFrameHints>();
        services.AddSingleton<UnknownHosts>();
        services.AddSingleton<GateAccessLog>();
        services.AddHostedService(provider => provider.GetRequiredService<GateAccessLog>());
        services.AddSingleton<GateConnections>();
        services.AddHostedService(provider => provider.GetRequiredService<GateConnections>());
        services.AddSingleton<GateHealth>();
        services.AddHostedService(provider => provider.GetRequiredService<GateHealth>());
        services.AddSingleton<WildcardProbes>();
        // Both talk to addresses an Admin chose, never follow redirects and send no cookies; the probe checks certificates.
        services.AddHttpClient<WildcardProbe>(client => client.Timeout = WildcardProbe.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        services.AddHttpClient<AppAddressTest>(client => client.Timeout = AppAddressTest.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => HealthHandler(acceptAnyCertificate: false));
        services.AddHttpClient(GateHealth.Client, client => client.Timeout = GateHealth.Timeout * 2)
            .ConfigurePrimaryHttpMessageHandler(() => HealthHandler(acceptAnyCertificate: false));
        services.AddHttpClient(GateHealth.UnverifiedClient, client => client.Timeout = GateHealth.Timeout * 2)
            .ConfigurePrimaryHttpMessageHandler(() => HealthHandler(acceptAnyCertificate: true));

        // After signing in, people may be sent back to a gated host.
        builder.SignInReturnHosts().Add((http, _) =>
            Task.FromResult(http.RequestServices.GetRequiredService<GateConfig>().Routes.Select(route => route.Host)));
    }

    /// <summary>Loads the routes, maps YARP's route endpoints (run by <see cref="GateMiddleware.UseGate"/>), the handshake and the bar's app list.</summary>
    public static void MapGateEndpoints(this WebApplication app)
    {
        var config = app.Services.GetRequiredService<GateConfig>();
        config.ReloadAsync().GetAwaiter().GetResult();

        var sources = ((IEndpointRouteBuilder)app).DataSources;
        var before = sources.Count;
        app.MapReverseProxy(pipeline => pipeline.Use(GateMiddleware.DecideAsync));
        config.UseEndpoints(sources.Count == before + 1 ? sources.Last() : throw new InvalidOperationException("MapReverseProxy added no endpoint data source."));

        app.MapGet(GateHandshake.PortalPath, GateHandshake.IssueAsync);
        app.MapGet(GateDockSignin.Path, (Delegate)GateDockSignin.PageAsync);
        app.MapGet(Sso.Jellyfin.JellyfinHandshake.PortalPath, Sso.Jellyfin.JellyfinHandshake.IssueAsync);
        app.MapBarAppsEndpoint();
        WildcardProbes.Map(app);
    }

    private static SocketsHttpHandler HealthHandler(bool acceptAnyCertificate)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = GateHealth.Timeout,
            // No pooling: a connection opened for an app that allows a local backend must never serve one that doesn't.
            PooledConnectionLifetime = TimeSpan.Zero,
            // Loopback only for a request whose app allows a local backend.
            ConnectCallback = (connect, cancellationToken) => BackendConnect.ConnectAsync(connect.DnsEndPoint,
                connect.InitialRequestMessage.Options.TryGetValue(BackendConnect.AllowLocal, out var allow) && allow, cancellationToken),
        };
        if (acceptAnyCertificate)
        {
#pragma warning disable CA5359 // Only for apps whose admin ticked "accept any certificate" (a NAS with a self-signed one).
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
        }

        return handler;
    }

    /// <summary>
    /// YARP's client factory with a short connect timeout, so an app that is down shows its page quickly; an app may
    /// have its own (<see cref="GateConfig.ConnectTimeoutMetadata"/> on its cluster).
    /// </summary>
    internal sealed class GateHttpClientFactory(ILogger<ForwarderHttpClientFactory> logger) : ForwarderHttpClientFactory(logger)
    {
        protected override void ConfigureHandler(ForwarderHttpClientContext context, SocketsHttpHandler handler)
        {
            base.ConfigureHandler(context, handler);
            handler.ConnectTimeout = ConnectTimeout(context.NewMetadata);
            var allowLocal = AllowsLocal(context.NewMetadata);
            if (!allowLocal)
            {
                handler.ConnectCallback = (connect, cancellationToken) => BackendConnect.ConnectAsync(connect.DnsEndPoint, allowLocal: false, cancellationToken);
            }
        }

        protected override bool CanReuseOldClient(ForwarderHttpClientContext context) =>
            base.CanReuseOldClient(context) && ConnectTimeout(context.OldMetadata) == ConnectTimeout(context.NewMetadata) &&
            AllowsLocal(context.OldMetadata) == AllowsLocal(context.NewMetadata);

        private static bool AllowsLocal(IReadOnlyDictionary<string, string>? metadata) =>
            metadata?.GetValueOrDefault(GateConfig.AllowLocalMetadata) == "true";

        internal static TimeSpan ConnectTimeout(IReadOnlyDictionary<string, string>? metadata) =>
            metadata?.GetValueOrDefault(GateConfig.ConnectTimeoutMetadata) is { } text &&
            int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
            GateRules.IsConnectTimeout(seconds)
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.FromSeconds(GateRules.DefaultConnectTimeoutSeconds);
    }
}
