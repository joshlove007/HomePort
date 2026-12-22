using HomePort.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using HealthCheckResult = Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult;

namespace HomePort.Web.Health;

/// <summary>Ready when the database answers a query, so a migration that failed or a locked file shows as not ready.</summary>
internal sealed class DatabaseReadyCheck(HomePortDb db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await db.Users.AsNoTracking().AnyAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The answer only ever says Healthy or Unhealthy; what went wrong goes to the log, never to the caller.
            return HealthCheckResult.Unhealthy("The database didn't answer", exception);
        }
    }
}
