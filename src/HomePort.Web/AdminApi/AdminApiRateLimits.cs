using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The admin API's rate limits, per token (or per person for a session; per address otherwise): reads and writes in
/// separate buckets, and the setup call per address. Over the limit is <c>429</c> with <c>Retry-After</c> and a problem
/// body. They run before authorization (<see cref="AdminApiSetup.UseHomePortAdminApiLimits"/>), so a call refused for a
/// scope or level counts too. Failed tokens are limited before this, per address (<see cref="ApiTokens.ApiTokenAuth.FailureLimit"/>).
/// </summary>
internal static class AdminApiRateLimits
{
    public const string Policy = "homeport-admin-api";
    public const string SetupPolicy = "homeport-admin-api-setup";

    /// <summary>The Logbook routes' own limit per token, instead of the read and write ones (docs/logbook-events.md §9).</summary>
    public const string LogbookPolicy = "homeport-logbook";

    public const int LogbookBurst = 300;

    public const int ReadsPerMinute = 300;
    public const int WritesPerMinute = 60;
    public const int SetupCalls = 5;

    public static readonly TimeSpan SetupWindow = TimeSpan.FromMinutes(15);

    public static void AddAdminApiRateLimits(this IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, _) =>
        {
            var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? (int)Math.Ceiling(retryAfter.TotalSeconds) : 60;
            context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            await AdminProblem.WriteAsync(context.HttpContext, StatusCodes.Status429TooManyRequests, "rate-limited",
                "Too many requests. Wait for the time in Retry-After, then go on.");
        };

        options.AddPolicy(Policy, http =>
        {
            var who = AgentAuth.CallerFrom(http.User)?.Key ?? "ip:" + Address(http);
            var read = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
            return RateLimitPartition.GetFixedWindowLimiter((read ? "read:" : "write:") + who, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = read ? ReadsPerMinute : WritesPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
        });

        options.AddPolicy(LogbookPolicy, http =>
            RateLimitPartition.GetTokenBucketLimiter(AgentAuth.CallerFrom(http.User)?.Key ?? "ip:" + Address(http), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = LogbookBurst,
                TokensPerPeriod = 5,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
            }));

        options.AddPolicy(SetupPolicy, http => RateLimitPartition.GetFixedWindowLimiter("setup:" + Address(http), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = SetupCalls,
            Window = SetupWindow,
            QueueLimit = 0,
        }));
    });

    private static string Address(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
