using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Antiforgery;

namespace HomePort.Web.Auth;

internal static class SignOutEndpoints
{
    public const string SignOutPath = "/signout";

    /// <summary>
    /// <c>POST /signout</c> from the portal's user menu: ends the session (signing-out hooks included) and goes home.
    /// Only a POST with a valid antiforgery token signs out, so another site can't sign people out with a link or image.
    /// A single sign-on whose provider signs out with HomePort goes on to the provider (<see cref="OidcLogout"/>) through a
    /// page that continues by itself: a form post may only redirect to HomePort (Content-Security-Policy form-action).
    /// </summary>
    public static void MapSignOutEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(SignOutPath, async (HttpContext http, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.BadRequest();
            }

            // HomePort's session ends first: reaching the provider (which may be slow or down) is best effort afterwards.
            var signOut = await OidcLogout.PrepareSignOutAsync(http);
            await Sessions.EndAsync(http);
            var atProvider = signOut is null ? null : await OidcLogout.EndSessionUrlAsync(http, signOut);
            return atProvider is { } provider
                ? OidcErrors.ContinuePage("Signing out", "Signing you out", $"Signing you out of {provider.ProviderName} too…", provider.Url, $"Continue to {provider.ProviderName}")
                : Results.Redirect("/");
        });
    }
}
