using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin.Audit;

internal static class AuditEndpoints
{
    public const string ExportPath = "/admin/audit/export";

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(ExportPath, ExportAsync).RequireGroup(GroupLevels.Admin);
        return app;
    }

    /// <summary>The entries matching the audit page's filter (see <see cref="AuditFilter.FromQuery"/>) as CSV. Admins only.</summary>
    private static async Task ExportAsync(HttpContext http, HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        // A download link another site could make an admin follow; it would leave an audit.export entry for nothing.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var filter = AuditFilter.FromQuery(http.Request.Query);
        var now = time.GetUtcNow().UtcDateTime;
        // Redact the typed fields before URL-encoding them: encoded, "token=abc" no longer looks like a secret.
        var recorded = filter with { User = Redacted(filter.User), ActionPrefix = Redacted(filter.ActionPrefix) };
        AdminAudit.Add(db, CurrentUser.From(http), time, "audit.export", recorded.ToQueryString() is { Length: > 0 } query ? query : "everything");
        await db.SaveChangesAsync(cancellationToken);

        http.Response.ContentType = "text/csv; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"homeport-audit-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.csv\"";
        http.Response.Headers.CacheControl = "no-store";
        var entries = await filter.ApplyAsync(db, cancellationToken);
        await AuditCsv.WriteAsync(http.Response.Body, entries.AsAsyncEnumerable(), cancellationToken);
    }

    private static string? Redacted(string? value) => value is null ? null : AuditRedaction.Redact(value);
}
