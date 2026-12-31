using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HomePort.Web.Health;

/// <summary>
/// HomePort's own operations (docs/deploy.md "Monitoring"): <c>/healthz</c> says the process runs (the container's
/// healthcheck), <c>/healthz/ready</c> that it can serve (the database answers), <c>/metrics</c> counts for Prometheus
/// behind an API token. Also the daily update check and the credential reminders.
/// </summary>
internal static class HealthSetup
{
    public const string LivePath = "/healthz";
    public const string ReadyPath = "/healthz/ready";
    private const string ReadyTag = "ready";

    public static bool IsReadyCheck(HealthCheckRegistration check) => check.Tags.Contains(ReadyTag);

    public static void AddHomePortHealth(this WebApplicationBuilder builder)
    {
        builder.Services.AddHealthChecks()
            .AddCheck<DatabaseReadyCheck>("database", tags: [ReadyTag], timeout: TimeSpan.FromSeconds(10));

        builder.Services.AddSingleton<AppRestart>();
        builder.Services.AddHttpClient(UpdateCheck.ClientName, http =>
        {
            http.Timeout = TimeSpan.FromSeconds(15);
            http.MaxResponseContentBufferSize = 256 * 1024;
            http.DefaultRequestHeaders.UserAgent.ParseAdd(HomePort.Integrations.IntegrationHttp.UserAgentProduct);
        });
        builder.Services.AddSingleton<UpdateCheck>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<UpdateCheck>());
        builder.Services.AddHostedService<CredentialReminderWorker>();
    }

    public static void MapHomePortHealth(this WebApplication app)
    {
        // Liveness never touches the database: a slow disk shouldn't get the container restarted.
        app.MapHealthChecks(LivePath, new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks(ReadyPath, new HealthCheckOptions
        {
            Predicate = IsReadyCheck,
            ResponseWriter = (http, report) =>
            {
                http.Response.Headers[AppRestart.InstanceHeader] = http.RequestServices.GetRequiredService<AppRestart>().Instance;
                http.Response.ContentType = "text/plain";
                return http.Response.WriteAsync(report.Status.ToString());
            },
        });
        app.MapGet(HomePortMetrics.Path, HomePortMetrics.GetAsync);
    }
}
