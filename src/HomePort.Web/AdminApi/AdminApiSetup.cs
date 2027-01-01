using HomePort.Web.ApiTokens;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;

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
        services.AddSingleton<Logbook.LogbookLimits>();
        services.AddSingleton(new Logbook.LogbookCaps());
        services.AddSingleton<Logbook.LogbookNotifier>();
        services.AddHostedService(provider => provider.GetRequiredService<Logbook.LogbookNotifier>());
        services.AddHostedService<Logbook.LogbookRetention>();
        services.AddAdminApiOpenApi();
        services.AddCompatOpenApi();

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
    /// Before authentication, so a failing bearer check is caught too: problem details for anything that fails under
    /// <c>/api/admin/v1</c> (and for a request it couldn't read, which ASP.NET Core answers with an empty 400 or 415),
    /// request bodies kept for idempotency keys, and the token read counts. Bodies sent anywhere in HomePort go through
    /// <see cref="RequestBody"/>.
    /// </summary>
    public static void UseHomePortAdminApi(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var openApi = http.Request.Path.StartsWithSegments("/openapi");
            var body = RequestBody.Attach(http);
            if (!http.Request.Path.StartsWithSegments(AdminApiEndpoints.BasePath) && !openApi)
            {
                try
                {
                    await next(http);
                }
                catch (Exception) when (body?.Refusal is not null && !http.Response.HasStarted)
                {
                    await body.AnswerAsync();
                    return;
                }

                // ASP.NET Core catches it when it reads the body for the endpoint, and answers with a bare status.
                if (body?.Refusal is not null && !http.Response.HasStarted)
                {
                    await body.AnswerAsync();
                }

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
            catch (Exception) when (body?.Refusal is not null && !http.Response.HasStarted)
            {
                await body.AnswerAsync();
                return;
            }
            catch (BadHttpRequestException bad) when (!http.Response.HasStarted)
            {
                // A body or query value the endpoint couldn't read (thrown in Development, an empty answer otherwise).
                http.Response.Clear();
                await WriteUnreadableAsync(http, bad.StatusCode);
                return;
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

            if (body?.Refusal is not null && !http.Response.HasStarted)
            {
                await body.AnswerAsync();
                return;
            }

            if (!http.Response.HasStarted && http.Response.StatusCode >= 400 && http.Response.ContentType is null && http.Response.ContentLength is null)
            {
                await WriteUnreadableAsync(http, http.Response.StatusCode);
                return;
            }

            if (HttpMethods.IsGet(http.Request.Method) && http.Response.StatusCode < 400 && AgentAuth.CallerFrom(http.User) is { IsToken: true } caller)
            {
                http.RequestServices.GetRequiredService<AdminApiReads>().Note(caller, AdminApiEndpoints.AreaOf(http));
            }
        });
    }

    /// <summary>
    /// After authentication and before authorization: the token is checked first, so the rate limits go by token, and
    /// a call its scopes refuse still counts against them.
    /// </summary>
    public static void UseHomePortAdminApiLimits(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<AdminApiAccess>() is not null)
            {
                // Authorization asks the same handler again and gets this answer back, without a second check.
                var result = await http.AuthenticateAsync(AgentAuth.Scheme);
                if (result.Succeeded)
                {
                    http.User = result.Principal;
                }
            }

            await next(http);
        });
        app.UseRateLimiter();
    }

    private static Task WriteUnreadableAsync(HttpContext http, int status) => Unreadable(status).ExecuteAsync(http);

    /// <summary>The problem for a request that couldn't be read, which ASP.NET Core would answer without a body.</summary>
    internal static IResult Unreadable(int status) => status switch
    {
        StatusCodes.Status400BadRequest => AdminProblem.Result(status, AdminProblem.CodeFor(status),
            "The request couldn't be read: check the body is JSON of the right shape and each query value is the right kind."),
        StatusCodes.Status413PayloadTooLarge => AdminProblem.Result(status, AdminProblem.CodeFor(status), "The body is too large."),
        StatusCodes.Status415UnsupportedMediaType => AdminProblem.Result(status, AdminProblem.CodeFor(status),
            "Send the body as JSON, with Content-Type: application/json."),
        _ => AdminProblem.Result(status, AdminProblem.CodeFor(status), "The request was refused."),
    };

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
        api.MapCapabilities();
        Certificates.CertificatesApiEndpoints.MapCertificatesAdminApi(api);
        Gate.Proxy.GateApiEndpoints.MapGateAdminApi(api);
        Tabs.TabsApiEndpoints.MapTabsAdminApi(api);
        Tabs.PortalModeApiEndpoints.MapPortalModeAdminApi(api);
        Address.AddressEndpoints.MapAddressAdminApi(api);
        Settings.SettingsApiEndpoints.MapSettingsAdminApi(api);
        Https.HttpsSetup.MapHttpsAdminApi(api);
        Tabs.CategoriesApiEndpoints.MapCategoriesAdminApi(api);
        Users.GroupsApiEndpoints.MapGroupsAdminApi(api);
        Users.UsersApiEndpoints.MapUsersAdminApi(api);
        Homepage.HomepageApiEndpoints.MapHomepageAdminApi(api);
        Announcements.AnnouncementsApiEndpoints.MapAnnouncementsAdminApi(api);
        Plans.PlansApiEndpoints.MapPlansAdminApi(api);
        Logbook.LogbookEndpoints.MapLogbookApi(api);

        // Anything else under the group is a problem-details 404, never a page. "{**path}", since the default pattern
        // leaves out paths whose last segment looks like a file name (x.json). Routing also lands here when a route
        // takes JSON and the body isn't marked as JSON (without this fallback it would answer an empty 415), so such a
        // body (with a length or chunked) is a 415 here: no admin API route takes anything else.
        api.MapFallback("{**path}", (HttpRequest request) =>
                (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true || !string.IsNullOrEmpty(request.ContentType)) && !request.HasJsonContentType()
                    ? AdminApiSetup.Unreadable(StatusCodes.Status415UnsupportedMediaType)
                    : AdminProblem.Result(StatusCodes.Status404NotFound, "not-found",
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
