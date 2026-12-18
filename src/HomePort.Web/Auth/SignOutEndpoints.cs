using Microsoft.AspNetCore.Antiforgery;

namespace HomePort.Web.Auth;

internal static class SignOutEndpoints
{
    public const string SignOutPath = "/signout";

    /// <summary>
    /// <c>POST /signout</c> from the portal's user menu: ends the session (signing-out hooks included) and goes home.
    /// Only a POST with a valid antiforgery token signs out, so another site can't sign people out with a link or image.
    /// </summary>
    public static void MapSignOutEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(SignOutPath, async (HttpContext http, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.BadRequest();
            }

            await Sessions.EndAsync(http);
            return Results.Redirect("/");
        });
    }
}
