using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Sso.Jellyfin;

namespace HomePort.Web.Compat;

/// <summary>The Jellyfin SSO plugin routes from docs/spec/api/settings.md: <c>GET</c> (status) and <c>POST</c> (install) <c>/sso/jellyfin/plugin</c>.</summary>
internal static class JellyfinPluginCompatEndpoints
{
    public static RouteGroupBuilder MapJellyfinPluginCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/sso/jellyfin/plugin", StatusAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        // Installing changes Jellyfin and restarts it, so a browser may only ask from HomePort's own pages.
        api.MapPost("/sso/jellyfin/plugin", InstallAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        return api;
    }

    private static async Task<IResult> StatusAsync(HttpContext http, CancellationToken cancellationToken) =>
        ToResponse(await JellyfinPlugin.StatusAsync(http.RequestServices, cancellationToken));

    private static async Task<IResult> InstallAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken) =>
        await SaveCheck.RefusalAsync(db, cancellationToken) is { } gone
            ? gone.ToCompatResult()
            : ToResponse(await JellyfinPlugin.InstallAsync(http.RequestServices, cancellationToken));

    private static IResult ToResponse(JellyfinPlugin.Result result) =>
        result.Succeeded
            ? OrganizrResponse.Success(result.Data, result.Message)
            : OrganizrResponse.Error(result.Message, result.Status, result.Data);
}
