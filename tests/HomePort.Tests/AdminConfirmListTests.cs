using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Every page and route an Admin's or Co-Admin's session can change something with, sorted by whether one of its changes
/// asks the person to confirm it's them (<see cref="HomePort.Web.Admin.AdminCall.ConfirmAsync"/>, docs/sso.md "What else asks
/// for it"). A new one belongs in one of the two lists. What each asks for is in the other tests: a new setting on a page
/// that's here already isn't noticed.
/// </summary>
public sealed class AdminConfirmListTests
{
    private static readonly HashSet<string> Asks = new(StringComparer.Ordinal)
    {
        // Who gets in, and with what.
        "PAGE /admin/signin", "PAGE /admin/signin/directory-groups", "PAGE /admin/oidc", "PAGE /admin/oidc/{Provider}",
        "PAGE /admin/oidc/ship/setup", "PAGE /admin/oidc/ship/people", "PAGE /admin/oidc/ship/local-account",
        "PAGE /admin/users", "PAGE /admin/user-attributes", "PAGE /admin/recovery", "PAGE /admin/groups",
        "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}", "POST /admin/users/{id:int}/reset-2fa",
        "POST /api/admin/v1/users", "PATCH /api/admin/v1/users/{id:int}", "PUT /api/admin/v1/users/{id:int}/password", "POST /api/admin/v1/users/{id:int}/reset-2fa",
        "POST /api/v2/users", "PUT /api/v2/users/{id:int}", "PATCH /api/admin/v1/groups/{id:int}", "PUT /api/v2/groups/{id:int}", "PUT /api/v2/config",
        // Where what people type and send goes.
        "PAGE /admin/sso/apps", "PAGE /admin/sso/jellyfin", "PAGE /admin/sso/seerr", "PAGE /admin/email", "PAGE /admin/forward-auth",
        "PAGE /admin/gate", "PATCH /api/admin/v1/gate/apps/{id:int}", "POST /api/admin/v1/gate/import", "PAGE /admin/tabs", "PAGE /admin/portal",
        "PAGE /admin/address", "PAGE /admin/gate/https", "PAGE /admin/gate/certificates", "PAGE /admin/homepage", "POST /api/v2/certificate/custom",
        // Everything at once, or what's written down about it.
        "PAGE /admin/import", "PAGE /admin/backups", "PAGE /admin/plans/{Id}", "PAGE /admin/audit", "PAGE /admin/security-alerts",
    };

    private static readonly HashSet<string> DoesNotNeedIt = new(StringComparer.Ordinal)
    {
        // Nothing to save there, or it only finishes what was confirmed before.
        "PAGE /admin", "PAGE /admin/gate/try", "PAGE /admin/logbook", "PAGE /admin/logbook/{Id:long}", "PAGE /admin/plans", "PAGE /admin/plugins",
        "PAGE /admin/dock/return", "POST /admin/address/confirm", "POST /api/directory-groups/preview", "POST /api/tabs/frame-check",
        "POST /api/admin/v1/tabs/{id:int}/frame-check", "PAGE /admin/profiles",
        // A session is sent to the page, or refused: only tokens and the first setup use these.
        "PATCH /api/admin/v1/address", "POST /api/admin/v1/certificates/requests", "PUT /api/admin/v1/certificates/requests/{requestId}/chain",
        "DELETE /api/admin/v1/certificates/{id}", "DELETE /api/admin/v1/certificates/{id}/previous", "POST /api/admin/v1/setup", "POST /mcp",
        "POST /api/admin/v1/logbook/events", "POST /api/admin/v1/logbook/sources", "POST /api/admin/v1/logbook/sources/{installId}/rotations",
        "DELETE /api/admin/v1/logbook/sources/me", "POST /api/v2/wizard",
        // Proposing a plan changes nothing yet, and approving it asks on its page.
        "POST /api/admin/v1/plans", "POST /api/admin/v1/plans/{id}/cancel",
        // Only takes something away.
        "PAGE /admin/users/{UserId:int}/sessions", "DELETE /api/admin/v1/users/{id:int}/sessions", "DELETE /api/admin/v1/users/{id:int}", "DELETE /api/v2/users/{id:int}",
        "DELETE /api/admin/v1/tokens", "DELETE /api/admin/v1/tokens/{id:int}", "DELETE /api/admin/v1/gate/apps/{id:int}", "DELETE /api/v2/backup/{filename}", "DELETE /api/v2/log/{number?}",
        // Whether the gate runs and which networks are at home, never where an app leads.
        "PUT /api/admin/v1/gate/settings",
        // Looks, order, words and ordinary groups. A stored secret stays masked and with its address.
        "PAGE /admin/announcements", "POST /api/admin/v1/announcements", "PATCH /api/admin/v1/announcements/{id:int}", "DELETE /api/admin/v1/announcements/{id:int}",
        "PAGE /admin/categories", "POST /api/admin/v1/categories", "PATCH /api/admin/v1/categories/{id:int}", "DELETE /api/admin/v1/categories/{id:int}", "PUT /api/admin/v1/categories/order",
        "POST /api/v2/categories", "PUT /api/v2/categories", "PUT /api/v2/categories/{id:int}", "DELETE /api/v2/categories/{id:int}",
        "PAGE /admin/tabs/import", "POST /api/admin/v1/tabs", "PATCH /api/admin/v1/tabs/{id:int}", "PUT /api/admin/v1/tabs/by-name/{name}", "DELETE /api/admin/v1/tabs/{id:int}",
        "PUT /api/admin/v1/tabs/order", "POST /api/v2/tabs", "PUT /api/v2/tabs", "PUT /api/v2/tabs/{id:int}", "DELETE /api/v2/tabs/{id:int}",
        "POST /api/admin/v1/groups", "DELETE /api/admin/v1/groups/{id:int}", "POST /api/v2/groups", "DELETE /api/v2/groups/{id:int}",
        "PUT /api/admin/v1/homepage/order", "PUT /api/admin/v1/homepage/widgets/{type}", "PUT /api/admin/v1/portal/mode",
        "PAGE /admin/avatars", "PAGE /admin/youtube", "PAGE /admin/logbook/sources", "PAGE /admin/logbook/sources/{Id:int}", "PAGE /admin/sso/plex",
        "PAGE /admin/plugins/bookmarks", "PAGE /admin/plugins/chat", "PAGE /admin/plugins/healthchecks", "PAGE /admin/plugins/invites", "PAGE /admin/plugins/shuckstop", "PAGE /admin/plugins/speedtest",
        "POST /api/v2/plugins/bookmark/categories", "PUT /api/v2/plugins/bookmark/categories", "PUT /api/v2/plugins/bookmark/categories/{id:int}", "DELETE /api/v2/plugins/bookmark/categories/{id:int}",
        "POST /api/v2/plugins/bookmark/tabs", "PUT /api/v2/plugins/bookmark/tabs", "PUT /api/v2/plugins/bookmark/tabs/{id:int}", "DELETE /api/v2/plugins/bookmark/tabs/{id:int}",
        "POST /api/v2/image", "DELETE /api/v2/image/{image}", "POST /api/v2/news/{id}", "POST /api/v2/backup", "PUT /api/v2/database/journal/{option}",
        "POST /api/v2/plugins/manage/{plugin}", "DELETE /api/v2/plugins/manage/{plugin}", "POST /api/v2/themes/manage/{theme}", "DELETE /api/v2/themes/manage/{theme}",
        "POST /api/v2/plugins/php-mailer/email/send", "POST /api/v2/sso/jellyfin/plugin", "POST /api/v2/ping",
        "POST /api/v2/homepage/sabnzbd/queue/pause", "POST /api/v2/homepage/sabnzbd/queue/resume",
    };

    // The homepage apps' own pages and the connection tests, whichever apps there are.
    private static bool IsAppPageOrTest(string route) =>
        route.StartsWith("PAGE /admin/homepage/", StringComparison.Ordinal) || route.StartsWith("POST /api/v2/test/", StringComparison.Ordinal);

    [Fact]
    public void Every_page_and_route_that_changes_something_is_in_one_of_the_lists()
    {
        using var factory = new HomePortFactory();
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(ForAdmins)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"]).Select(method => Name(method, endpoint)))
            .Where(route => !route.StartsWith("GET ", StringComparison.Ordinal) && !route.StartsWith("HEAD ", StringComparison.Ordinal) && !IsAppPageOrTest(route))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(routes.Count > 100, $"Only {routes.Count} routes found");
        Assert.Empty(Asks.Intersect(DoesNotNeedIt));
        Assert.Empty(routes.Except(Asks).Except(DoesNotNeedIt).Order());
        // Gone ones leave the lists too.
        Assert.Empty(Asks.Union(DoesNotNeedIt).Except(routes).Order());
    }

    // An Admin or Co-Admin level by any of the three ways to ask for one, and everything under /admin and the admin API.
    private static bool ForAdmins(RouteEndpoint endpoint)
    {
        var path = "/" + endpoint.RoutePattern.RawText!.TrimStart('/');
        return !path.Contains("{**", StringComparison.Ordinal) &&
            (path == "/admin" || path.StartsWith("/admin/", StringComparison.Ordinal) || path.StartsWith("/api/admin/", StringComparison.Ordinal) ||
             endpoint.Metadata.GetMetadata<CompatGroupLevel>() is { MaxLevel: <= GroupLevels.CoAdmin } ||
             endpoint.Metadata.GetMetadata<AdminApiAccess>() is not null ||
             endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == GroupPolicyProvider.PolicyName(GroupLevels.Admin) || data.Policy == GroupPolicyProvider.PolicyName(GroupLevels.CoAdmin)) ||
             // These check the level themselves.
             path is "/api/v2/users/{id:int}" or "/api/v2/wizard");
    }

    private static string Name(string method, RouteEndpoint endpoint)
    {
        var path = "/" + endpoint.RoutePattern.RawText!.Trim('/');
        return endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Components.Endpoints.ComponentTypeMetadata>() is not null
            ? method == "POST" ? $"PAGE {path}" : $"GET {path}"
            : $"{method} {path}";
    }
}
