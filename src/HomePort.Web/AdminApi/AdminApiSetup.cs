using HomePort.Web.ApiTokens;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace HomePort.Web.AdminApi;

/// <summary>
/// HomePort's own admin API, <c>/api/admin/v1</c>, for scripts and AI agents (see docs/admin-api.md): token and session
/// authentication with scopes (<see cref="AgentAuth"/>), rate limits, problem details, ETags and idempotency keys,
/// the OpenAPI document, the setup token of a fresh install, and the read counts for the audit log.
/// </summary>
internal static partial class AdminApiSetup
{
    public static void AddHomePortAdminApi(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, AgentAuth.Handler>(AgentAuth.Scheme, null);
        services.AddSingleton<IAuthorizationHandler, AdminApiAccessHandler>();
        services.AddAdminApiRateLimits();
        services.AddAdminApiOpenApi();

        var setup = new SetupOptions();
        builder.Configuration.GetSection(SetupOptions.SectionName).Bind(setup);
        services.AddSingleton(setup);
        services.AddSingleton<SetupToken>();
        services.AddHostedService<SetupTokenStartup>();

        services.AddSingleton<RecentProblems>();
        services.AddSingleton<ILoggerProvider>(provider => provider.GetRequiredService<RecentProblems>());
        services.AddSingleton<AdminApiReads>();
        services.AddHostedService(provider => provider.GetRequiredService<AdminApiReads>());
    }

    /// <summary>
    /// After authorization (so the rate limits know the token): problem details for anything that fails under
    /// <c>/api/admin/v1</c>, request bodies kept for idempotency keys, the rate limiter, and the token read counts.
    /// </summary>
    public static void UseHomePortAdminApi(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var openApi = http.Request.Path.StartsWithSegments("/openapi");
            if (!http.Request.Path.StartsWithSegments(AdminApiEndpoints.BasePath) && !openApi)
            {
                await next(http);
                return;
            }

            // Answers depend on who asks: no cache, shared or not, may keep them.
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            if (openApi)
            {
                await next(http);
                return;
            }

            Idempotency.PrepareRequest(http);
            try
            {
                await next(http);
            }
            catch (Exception exception) when (!http.Response.HasStarted && exception is not OperationCanceledException)
            {
                // Only the kind of failure: an exception's message can quote data from the database or the request.
                LogFailed(app.Logger, http.Request.Method, AgentAuth.RoutePattern(http), exception.GetType().Name);
                http.Response.Clear();
                await AdminProblem.WriteAsync(http, StatusCodes.Status500InternalServerError, "server-error",
                    "Something went wrong in HomePort. Nothing about it is in this answer; an Admin can read GET /api/admin/v1/diagnostics.");
                return;
            }

            if (HttpMethods.IsGet(http.Request.Method) && http.Response.StatusCode < 400 && AgentAuth.CallerFrom(http.User) is { IsToken: true } caller)
            {
                http.RequestServices.GetRequiredService<AdminApiReads>().Note(caller, AdminApiEndpoints.AreaOf(http));
            }
        });
        app.UseRateLimiter();
    }

    [LoggerMessage(EventId = 2505, Level = LogLevel.Error, Message = "Admin API {Method} {Route} failed ({Error})")]
    private static partial void LogFailed(ILogger logger, string method, string route, string error);
}

/// <summary>The <c>/api/admin/v1</c> route group and the OpenAPI document. Each area maps its own endpoints here.</summary>
internal static class AdminApiEndpoints
{
    public const string BasePath = "/api/admin/v1";

    public static void MapAdminApiEndpoints(this WebApplication app)
    {
        var api = app.MapGroup(BasePath);
        api.MapSetupEndpoint();
        api.MapOverviewEndpoints();
        api.MapTokensEndpoints();
        Gate.Proxy.GateApiEndpoints.MapGateAdminApi(api);
        Tabs.TabsApiEndpoints.MapTabsAdminApi(api);
        Tabs.CategoriesApiEndpoints.MapCategoriesAdminApi(api);
        Users.GroupsApiEndpoints.MapGroupsAdminApi(api);
        Plans.PlansApiEndpoints.MapPlansAdminApi(api);

        // Anything else under the group is a problem-details 404, never a page.
        api.MapFallback(() => AdminProblem.Result(StatusCodes.Status404NotFound, "not-found",
                "There's no such admin API route. The routes are listed in /openapi/v1.json (needs the read scope)."))
            .ExcludeFromDescription();

        app.MapAdminApiOpenApi();
    }

    /// <summary>The first segment after the base path of the matched route (<c>tokens</c>, <c>overview</c>), for the read counts.</summary>
    internal static string AreaOf(HttpContext http)
    {
        var pattern = AgentAuth.RoutePattern(http);
        var rest = pattern.StartsWith(BasePath + "/", StringComparison.OrdinalIgnoreCase) ? pattern[(BasePath.Length + 1)..] : pattern.TrimStart('/');
        var end = rest.IndexOf('/', StringComparison.Ordinal);
        return end < 0 ? rest : rest[..end];
    }
}
