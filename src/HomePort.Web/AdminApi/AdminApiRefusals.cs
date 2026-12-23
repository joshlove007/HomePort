using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.SelfService;

namespace HomePort.Web.AdminApi;

/// <summary>
/// Audits what an API token was refused (<c>api.refused</c>, through <c>api:&lt;id&gt;</c>): a scope or level it lacked, and
/// a 403 its handler answered (another token to revoke, someone else's item). Written in a scope of its own, after any
/// rolled-back change. At most <see cref="Limit"/> per token in <see cref="Window"/>, so a looping agent can't flood the
/// log; the refusals themselves go on regardless.
/// </summary>
internal static class AdminApiRefusals
{
    public const int Limit = 30;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    public static async Task RecordAsync(HttpContext http, AgentAuth.ApiCaller token, string message, string kind = AdminVia.Api)
    {
        var services = http.RequestServices;
        var key = "api-refused:" + token.TokenId!.Value.ToString(CultureInfo.InvariantCulture);
        if (!services.GetRequiredService<RequestLimits>().TryHit(key, Limit, Window))
        {
            return;
        }

        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var detail = $"{http.Request.Method} {AgentAuth.RoutePattern(http)}: {message}";
        db.AuditLog.Add(new AuditEntry
        {
            Time = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
            UserId = token.UserId,
            Username = token.Username,
            Action = "api.refused",
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
            Via = AdminVia.Token(token.TokenId.Value, token.TokenName ?? string.Empty, kind).Stamp,
        });
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
