using HomePort.Web.Auth;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Web.Connect;

/// <summary>Connect SHIP's services, its return, and the link SHIP's own "Connect HomePort" opens.</summary>
internal static class ShipConnectSetup
{
    private const string Prefix = "connect_";

    public static void AddHomePortConnect(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ShipConnectAttempts>();
        builder.Services.AddSingleton<ConnectedSecrets>();
        builder.Services.AddSingleton<ShipExchange>();
        builder.Services.AddSingleton<ShipConnect>();
    }

    /// <summary>
    /// SHIP's return (C29 §4), before anything else can put its address somewhere: the values of one of the caller's attempts are
    /// taken and the browser goes on to a page without them, so the code is out of the address bar at once. A <c>connect_*</c>
    /// value nobody asked for is dropped the same way, also for somebody who isn't signed in (the sign-in page would carry it along).
    /// An ordinary pairing's return goes on untouched, and one that nothing is known about goes to the Connect page.
    /// </summary>
    public static IApplicationBuilder UseShipConnect(this IApplicationBuilder app) => app.Use((http, next) =>
    {
        var request = http.Request;
        if (!HttpMethods.IsGet(request.Method) || !IsReturn(request.Path))
        {
            return next(http);
        }

        var query = request.Query;
        string? One(string name) => query[name] is { Count: 1 } values ? values[0] : null;
        string[] All(string name) => [.. query[name].Select(value => value ?? string.Empty)];
        string target;
        if (http.RequestServices.GetRequiredService<ShipConnect>().Accept(One("state"), CurrentUser.From(http),
                new(One("result"), One("capabilities"), One("surfaces"), One("gated"), All("connect_result"), All("connect_code"), All("connect_issuer"))) is { } attempt)
        {
            target = QueryHelpers.AddQueryString(request.PathBase + ShipConnect.PagePath, "attempt", attempt.Id);
        }
        else if (query.Keys.Any(IsConnect) && !http.RequestServices.GetRequiredService<DockPairing>().Knows(One("state")))
        {
            // HomePort restarted while SHIP's page was open, or it's long over: it began on the Connect page, which says so.
            target = QueryHelpers.AddQueryString(request.PathBase + ShipConnect.PagePath, "attempt", "over");
        }
        else if (query.Keys.Any(IsConnect))
        {
            target = QueryHelpers.AddQueryString(request.PathBase + DockPairing.ReturnPath, query.Where(p => !IsConnect(p.Key)));
        }
        else
        {
            return next(http);
        }

        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Redirect(target);
        return Task.CompletedTask;
    });

    // As the docking page itself answers: in any case, and with a slash at the end too.
    private static bool IsReturn(PathString path) => DockPairing.ReturnPath.Equals(path.Value?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Only fills in the address on the Connect page; anything that isn't a plain https address leaves it empty (C29 §10).</summary>
    public static IEndpointRouteBuilder MapShipConnect(this IEndpointRouteBuilder app)
    {
        app.MapGet(ShipConnect.FromShipPath, (HttpContext http) =>
        {
            var page = http.Request.PathBase + ShipConnect.PagePath;
            return Results.Redirect(http.Request.Query["address"] is { Count: 1 } given && ShipConnect.AddressOf(given[0], typed: false) is { } ship
                ? QueryHelpers.AddQueryString(page, "address", ship)
                : page);
        }).RequireGroup(GroupLevels.Admin);
        return app;
    }

    private static bool IsConnect(string name) => name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
}
