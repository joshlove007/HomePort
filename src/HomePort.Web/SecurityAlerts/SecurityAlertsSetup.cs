using HomePort.Integrations;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// Security alerts: a watcher that reads the audit log (and the admin group and TLS settings) in the background, a
/// throttle, and a sender that emails chosen admins, calls a signed webhook or publishes to ntfy. Page:
/// <c>/admin/security-alerts</c> (Admins only).
/// </summary>
internal static class SecurityAlertsSetup
{
    public static void AddHomePortSecurityAlerts(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddSingleton(SecurityAlertNetwork.Default);
        services.AddSingleton(SecurityAlertRetry.Default);
        foreach (var (name, allowLan) in new[] { (SecurityAlertNetwork.Client, false), (SecurityAlertNetwork.LanClient, true) })
        {
            services.AddHttpClient(name, http =>
                {
                    http.Timeout = SecurityAlertNetwork.Timeout;
                    http.DefaultRequestHeaders.UserAgent.ParseAdd(IntegrationHttp.UserAgentProduct);
                })
                .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<SecurityAlertNetwork>().CreateHandler(allowLan));
        }

        services.AddScoped<SecurityAlertChannels>();
        services.AddSingleton<SecurityAlertThrottle>();
        services.AddSingleton<SecurityAlertSender>();
        services.AddHostedService(provider => provider.GetRequiredService<SecurityAlertSender>());
        services.AddSingleton<SecurityAlertWatcher>();
        services.AddHostedService(provider => provider.GetRequiredService<SecurityAlertWatcher>());
    }
}
