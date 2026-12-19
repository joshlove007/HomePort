using HomePort.Integrations;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.ShuckStop;

namespace HomePort.Web.Plugins;

/// <summary>
/// The Chat, HealthChecks, Invites and ShuckStop plugins (docs/spec/plugins.md). Their Organizr routes are mapped with
/// the plugin list (<c>Compat/PluginsCompatEndpoints.cs</c>); the Bookmarks and SpeedTest plugins have folders of their own.
/// </summary>
internal static class PluginsSetup
{
    public static void AddHomePortPlugins(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddSingleton(PluginNetwork.Default);
        services.AddHttpClient<PluginHttp>(http =>
            {
                http.Timeout = TimeSpan.FromSeconds(30);
                http.DefaultRequestHeaders.UserAgent.ParseAdd(IntegrationHttp.UserAgentProduct);
            })
            .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<PluginNetwork>().CreateHandler());
        services.AddSingleton<PluginRuns>();
        services.AddSingleton<ChatHub>();
        services.AddScoped<HealthChecksRunner>();
        services.AddScoped<ShuckStopRunner>();
        services.AddSingleton<SchedulerHeartbeat>();
        services.AddHostedService<PluginScheduler>();
    }

    public static void MapPluginEndpoints(this IEndpointRouteBuilder app) => app.MapChatEndpoints();
}
