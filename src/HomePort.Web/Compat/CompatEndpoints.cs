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
        api.MapAuthCompat();
        api.MapLdapTestCompat();
        api.MapOidcCompat();
        api.MapTabsCompat();
        api.MapCategoriesCompat();
        api.MapUsersCompat();
        api.MapGroupsCompat();
        api.MapConfigCompat();
        api.MapLaunchCompat();
        api.MapPluginsCompat();
        api.MapHomepageCompat();

        // Anything under /api/v2 that no compat route matched, any method. Fallbacks run after every other route.
        api.MapFallback("{**path}", (HttpContext context) =>
            OrganizrResponse.EndpointNotFound(context.Request.PathBase + context.Request.Path, context.Request.Method));
        return api;
    }
}
