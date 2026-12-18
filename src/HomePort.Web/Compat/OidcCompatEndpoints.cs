using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's OIDC routes (docs/spec/api/auth.md, "OIDC"). Redirect URIs already registered at identity providers
/// point at <c>/api/v2/oidc/&lt;provider&gt;/callback</c>, so these paths must stay exactly as they are.
/// </summary>
internal static class OidcCompatEndpoints
{
    public static RouteGroupBuilder MapOidcCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/oidc/providers", OidcEndpoints.ProvidersAsync);
        api.MapGet("/oidc/{provider}/authorize", OidcEndpoints.AuthorizeAsync);
        api.MapGet("/oidc/{provider}/callback", OidcEndpoints.CallbackAsync);
        api.MapGet("/oidc/{provider}/test", OidcEndpoints.TestAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }
}
