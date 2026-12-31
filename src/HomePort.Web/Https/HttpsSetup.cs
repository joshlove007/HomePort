using HomePort.Web.Address;
using HomePort.Web.AdminApi;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace HomePort.Web.Https;

/// <summary>HomePort's own https (docs/https.md), off by default.</summary>
internal static class HttpsSetup
{
    private static readonly TimeSpan HandshakeWithin = TimeSpan.FromSeconds(5);

    public static void AddHomePortHttps(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpContextAccessor();
        var endpoints = new EdgeEndpoints();
        ((IConfigurationBuilder)builder.Configuration).Add(endpoints);
        builder.Services.AddSingleton(endpoints);
        builder.Services.AddSingleton<HostNetworks>();
        builder.Services.AddSingleton<OutgoingCheck>();
        builder.Services.AddSingleton<EdgeNames>();
        builder.Services.AddSingleton<EdgeCertificates>();
        builder.Services.AddSingleton<EdgeLimits>();
        builder.Services.AddSingleton<SeenVisitors>();
        builder.Services.AddSingleton<OpenConnections>();
        builder.Services.AddSingleton<EdgeListeners>();
        builder.Services.AddSingleton<ITriedSetting>(services => services.GetRequiredService<EdgeListeners>());
        builder.Services.AddHostedService(services => services.GetRequiredService<EdgeListeners>());
        builder.Services.Configure<SocketTransportOptions>(sockets => sockets.CreateBoundListenSocket = LowPorts.Listen);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            var services = kestrel.ApplicationServices;
            // Every port, so the http one can be closed on the address that's only for https. Kestrel adds this before what an
            // endpoint brings itself.
            kestrel.ConfigureEndpointDefaults(listen => listen.Use(next => connection => services.GetRequiredService<OpenConnections>().RunAsync(connection, next)));
            if (kestrel.ConfigurationLoader is not { } loader)
            {
                return;
            }

            loader.Endpoint(EdgeEndpoints.Https, endpoint =>
            {
                endpoint.ListenOptions.Use(next => connection => services.GetRequiredService<EdgeLimits>().RunAsync(connection, isRedirect: false, next));
                endpoint.ListenOptions.UseHttps(new TlsHandshakeCallbackOptions
                {
                    HandshakeTimeout = HandshakeWithin,
                    OnConnection = handshake => ValueTask.FromResult(
                        services.GetRequiredService<EdgeCertificates>().Answer(handshake, services.GetRequiredService<EdgeListeners>().Settings)),
                });
            });
            loader.Endpoint(EdgeEndpoints.Redirect, endpoint =>
                endpoint.ListenOptions.Use(next => connection => services.GetRequiredService<EdgeLimits>().RunAsync(connection, isRedirect: true, next)));
            endpoints.Attached = true;
        });
    }

    internal sealed record HttpsView(string State, int Port, int RedirectPort, string? Address, string? LocalUrl, IReadOnlyList<string>? Tunnels, bool Listening, bool RedirectListening, string? Problem, SeenVisitor You);

    internal sealed record VisitorsView(IReadOnlyList<VisitorSeen> Visitors);

    /// <summary>Reading only: https is changed on its page.</summary>
    public static void MapHttpsAdminApi(this RouteGroupBuilder api)
    {
        var https = api.MapGroup("/https").WithTags("HTTPS");
        https.MapGet("", (HttpContext http, EdgeListeners listeners) =>
            {
                var (settings, status) = (listeners.Settings, listeners.Status);
                return TypedResults.Ok(new HttpsView(settings.State.ToString().ToLowerInvariant(), settings.Port, settings.RedirectPort, settings.Address, settings.LocalUrl, settings.Tunnels,
                    status.Https, status.Redirect, status.Problem, EdgeRequests.Describe(http)));
            })
            .RequireAdminApi(AgentScopes.Read)
            .WithName("https.get")
            .WithSummary("Read HomePort's own HTTPS settings, whether its ports are open, and the address HomePort sees for this call");
        https.MapGet("/visitors", (SeenVisitors visitors) => TypedResults.Ok(new VisitorsView(visitors.Latest())))
            .RequireAdminApi(AgentScopes.AuditRead)
            .WithName("https.visitors")
            .WithSummary("The latest addresses HomePort saw, and which are unknown and why; empty while its own HTTPS is off");
    }
}
