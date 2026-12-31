using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Compat;

namespace HomePort.Web.Dock;

/// <summary>
/// <c>dock:changed</c> (protocol 1.5 §8.2): a docked app says somebody or a group changed there, and js/dock-host.js passes
/// on which app that was. Anybody signed in could call this without a frame, so it's only a reason for HomePort to read
/// SHIP itself, and only from somebody who sees SHIP's buttons and can open its tab, while that tab may say so
/// (<c>changes</c>). What the hint named never gets here, and the answer is always the same.
/// </summary>
internal static class DockChanged
{
    public const string Path = "/api/dock/changed";

    internal sealed record Hint(string? App);

    public static IEndpointRouteBuilder MapDockChanged(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, ChangedAsync).RequireGroup(GroupLevels.AnySignedIn);
        return app;
    }

    private static async Task<IResult> ChangedAsync(HttpContext http, Hint? hint, HomePortDb db, ShipRoles roles, ShipRefresh refresh, CancellationToken cancellationToken)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var caller = CurrentUser.From(http);
        if (hint?.App is { } app && (await roles.AccessAsync(db, caller.Id, cancellationToken)).SeesButtons &&
            await ShipDock.FindAsync(http.RequestServices, caller.GroupId, null, cancellationToken) is { TellsChanges: true } ship && ship.Origin == app)
        {
            // Not waited for: how long it takes says nothing to the caller either. The scheduled read makes up for a failed one.
            _ = refresh.RequestAsync(person: false).ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        return Results.NoContent();
    }
}
