namespace HomePort.Web.Admin.Audit;

internal static class AuditSetup
{
    /// <summary>The audit log viewer (<c>/admin/audit</c>) and the daily retention job.</summary>
    public static WebApplicationBuilder AddHomePortAudit(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<Hosting.CleanUpGuard>();
        builder.Services.AddHostedService<AuditRetention>();
        return builder;
    }
}
