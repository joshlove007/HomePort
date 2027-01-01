using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Antiforgery;

namespace HomePort.Web.Auth;

internal static class SignOutEndpoints
{
    public const string SignOutPath = "/signout";

    /// <summary>The form field that says where to land afterwards: <see cref="ThenSignIn"/>, or HomePort's home page.</summary>
    public const string ThenField = "then";

    public const string ThenSignIn = "signin";

    /// <summary>
    /// <c>POST /signout</c> from the portal's user menu, or from the sign-out page the HomePort bar links to: ends the
    /// session (signing-out hooks included) and goes home, or to the sign-in page when the form asks for it.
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
                if (CurrentUser.From(http).IsSignedIn)
                {
                    return Results.BadRequest();
                }

                // A page from before the session was locked: its form no longer counts, so ask again with one that does.
                if (ScreenLock.LockedSessionId(http) is not null)
                {
                    return Results.Redirect(http.Request.PathBase + SignOutPath);
                }

                // A page left open after its session timed out: there's nothing left to end, but they did sign out.
                return Results.Redirect(await AlreadyOutAsync(http));
            }

            var then = (await http.Request.ReadFormAsync(http.RequestAborted))[ThenField] == ThenSignIn ? AuthSetup.SignInPath : "/";

            // HomePort's session ends first: reaching the provider (which may be slow or down) is best effort afterwards.
            var signOut = await OidcLogout.PrepareSignOutAsync(http);
            var shipMayStay = signOut is null && await OidcLogout.ShipMayStayAsync(http);
            await Sessions.EndAsync(http);
            var atProvider = signOut is null ? null : await OidcLogout.EndSessionUrlAsync(http, signOut);
            return atProvider is { } provider
                ? OidcErrors.ContinuePage("Signing out", "Signing you out", $"Signing you out of {provider.ProviderName} too…", provider.Url, $"Continue to {provider.ProviderName}")
                // Still signed in to SHIP, perhaps: the sign-in page says so, with the way there.
                : signOut?.IsShip == true || shipMayStay ? Results.Redirect(OidcLogout.StillAtShipUrl(http))
                : Results.Redirect(then);
        })
        // The sign-out page (Components/Portal/SignOutPage.razor) shares the path, and page routes also take posts: this
        // endpoint goes first for a POST.
        .WithOrder(-1);
    }

    /// <summary>Signing out without a session (it had timed out, or another tab signed out): where to go.</summary>
    public static async Task<string> AlreadyOutAsync(HttpContext http)
    {
        OidcSetup.StayOnSignInPage(http);
        OidcChooser.Ended(http);
        return await OidcLogout.ShipMayStayAsync(http) ? OidcLogout.StillAtShipUrl(http) : http.Request.PathBase + AuthSetup.SignInPath;
    }
}
