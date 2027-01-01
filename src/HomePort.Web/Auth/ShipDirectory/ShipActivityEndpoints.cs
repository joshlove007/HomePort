using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// What counts as a person using HomePort (C30 §4). A request alone doesn't say so: open pages ask for badges, status and
/// redraws by themselves, and on the admin pages a click is a message on a connection that also carries those. So only the
/// browser decides: js/activity.js passes on real clicks and keys (<c>isTrusted</c>), and for a page opened from the
/// address bar or a bookmark the browser says a person did it (<c>Sec-Fetch-User</c>). A docked app's frame keeps its own clicks.
/// </summary>
internal static class ShipActivityEndpoints
{
    public const string Path = "/api/activity";

    /// <param name="Ago">How many seconds ago the last click or key was.</param>
    internal sealed record Used(int Ago);

    public static IEndpointRouteBuilder MapShipActivity(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, UsedAsync).RequireGroup(GroupLevels.AnySignedIn);
        return app;
    }

    public static IApplicationBuilder UseShipActivity(this IApplicationBuilder app) => app.Use((http, next) =>
    {
        if (http.Request.Headers["Sec-Fetch-User"] == "?1" && OidcRecheck.IsPageNavigation(http) && CurrentUser.From(http).SessionId is { } sessionId)
        {
            http.RequestServices.GetRequiredService<ShipActivity>().Note(sessionId, TimeSpan.Zero);
        }

        return next(http);
    });

    // 204: noted. 200 tells the page it can stop: this person didn't sign in with single sign-on.
    private static async Task<IResult> UsedAsync(HttpContext http, Used? used, HomePortDb db, ShipActivity activity, CancellationToken cancellationToken)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (CurrentUser.From(http).SessionId is not { } sessionId ||
            !await db.Sessions.AnyAsync(s => s.Id == sessionId && s.ProviderSid != null, cancellationToken))
        {
            return Results.Ok();
        }

        activity.Note(sessionId, TimeSpan.FromSeconds(used?.Ago ?? 0));
        return Results.NoContent();
    }
}
