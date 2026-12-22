using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr-compatible routes under <c>/api/v2</c>, implemented only from docs/spec/. Each area lives in its own file
/// here (for example <c>AuthCompatEndpoints.cs</c> with <c>MapAuthCompat(this RouteGroupBuilder api)</c>) and adds one
/// line below. Answer through <see cref="OrganizrResponse"/> and guard with <see cref="CompatAccess.RequireCompatGroup{TBuilder}"/>.
/// </summary>
internal static class CompatEndpoints
{
    public const string BasePath = "/api/v2";

    public static RouteGroupBuilder MapCompatEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(BasePath);
        // Compat answers depend on who's asking and carry settings and session data, so nothing may cache them unless
        // a route says otherwise itself (the image proxy does).
        api.AddEndpointFilter((context, next) =>
        {
            var response = context.HttpContext.Response;
            response.OnStarting(() =>
            {
                if (string.IsNullOrEmpty(response.Headers.CacheControl))
                {
                    response.Headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
        api.MapAuthCompat();
        api.MapLdapTestCompat();
        api.MapTestCompat();
        api.MapSetupTestCompat();
        api.MapOidcCompat();
        api.MapJellyfinPluginCompat();
        api.MapTabsCompat();
        api.MapCategoriesCompat();
        api.MapUsersCompat();
        api.MapRecoveryCompat();
        api.MapRegisterCompat();
        api.MapLockCompat();
        api.MapTwoFactorCompat();
        api.MapPlexCompat();
        api.MapGroupsCompat();
        api.MapConfigCompat();
        api.MapLaunchCompat();
        api.MapPluginsCompat();
        api.MapHomepageCompat();
        api.MapOpsCompat();
        api.MapGateApi();

        // Anything under /api/v2 that no compat route matched, any method. Fallbacks run after every other route.
        api.MapFallback("{**path}", (HttpContext context) =>
            OrganizrResponse.EndpointNotFound(context.Request.PathBase + context.Request.Path, context.Request.Method));
        return api;
    }
}
