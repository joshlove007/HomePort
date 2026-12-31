using System.Text.RegularExpressions;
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
public sealed partial class AdminConfirmListTests
{
    private static readonly HashSet<string> Asks = new(StringComparer.Ordinal)
    {
        // Who gets in, and with what.
        "PAGE /admin/signin", "PAGE /admin/signin/directory-groups", "PAGE /admin/oidc", "PAGE /admin/oidc/{Provider}",
        "PAGE /admin/oidc/ship/setup", "PAGE /admin/oidc/ship/people", "PAGE /admin/oidc/ship/local-account",
        "PAGE /admin/users", "PAGE /admin/user-attributes", "PAGE /admin/profiles", "PAGE /admin/recovery", "PAGE /admin/groups",
        "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}", "POST /admin/users/{id:int}/reset-2fa",
        "POST /api/admin/v1/users", "PATCH /api/admin/v1/users/{id:int}", "PUT /api/admin/v1/users/{id:int}/password", "POST /api/admin/v1/users/{id:int}/reset-2fa",
        "POST /api/v2/users", "PUT /api/v2/users/{id:int}", "PATCH /api/admin/v1/groups/{id:int}", "PUT /api/v2/groups/{id:int}", "PUT /api/v2/config",
        // Where what people type and send goes.
        "PAGE /admin/sso/apps", "PAGE /admin/sso/jellyfin", "PAGE /admin/sso/seerr", "PAGE /admin/email", "PATCH /api/admin/v1/settings/mail", "PAGE /admin/forward-auth",
        "PAGE /admin/tabs/import", "POST /api/admin/v1/tabs", "PATCH /api/admin/v1/tabs/{id:int}", "PUT /api/admin/v1/tabs/by-name/{name}",
        "POST /api/v2/tabs", "PUT /api/v2/tabs/{id:int}", "PAGE /admin/gate", "PATCH /api/admin/v1/gate/apps/{id:int}", "POST /api/admin/v1/gate/import", "PAGE /admin/tabs", "PAGE /admin/portal", "PATCH /api/admin/v1/settings/portal",
        "PAGE /admin/address", "PAGE /admin/gate/https", "PAGE /admin/gate/certificates", "PAGE /admin/homepage", "POST /api/v2/certificate/custom",
        // Everything at once, or what's written down about it.
        "PAGE /admin/import", "PAGE /admin/backups", "PAGE /admin/plans/{Id}", "PAGE /admin/audit", "PAGE /admin/security-alerts", "PATCH /api/admin/v1/settings/security-alerts",
        "PAGE /admin/logbook/sources",
    };

    private static readonly HashSet<string> DoesNotNeedIt = new(StringComparer.Ordinal)
    {
        // Nothing to save there, or it only finishes what was confirmed before.
        "PAGE /admin", "PAGE /admin/gate/try", "PAGE /admin/logbook", "PAGE /admin/logbook/{Id:long}", "PAGE /admin/plans", "PAGE /admin/plugins",
        "PAGE /admin/dock/return", "POST /admin/address/confirm", "POST /api/directory-groups/preview", "POST /api/tabs/frame-check",
        "POST /api/admin/v1/tabs/{id:int}/frame-check",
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
        // How often backups are made and how many are kept. Only a token needs admin:high to have fewer.
        "PATCH /api/admin/v1/settings/backups",
        // Looks, order, words and ordinary groups. A stored secret stays masked and with its address.
        "PAGE /admin/announcements", "POST /api/admin/v1/announcements", "PATCH /api/admin/v1/announcements/{id:int}", "DELETE /api/admin/v1/announcements/{id:int}",
        "PAGE /admin/categories", "POST /api/admin/v1/categories", "PATCH /api/admin/v1/categories/{id:int}", "DELETE /api/admin/v1/categories/{id:int}", "PUT /api/admin/v1/categories/order",
        "POST /api/v2/categories", "PUT /api/v2/categories", "PUT /api/v2/categories/{id:int}", "DELETE /api/v2/categories/{id:int}",
        "DELETE /api/admin/v1/tabs/{id:int}",
        "PUT /api/admin/v1/tabs/order", "PUT /api/v2/tabs", "DELETE /api/v2/tabs/{id:int}",
        "POST /api/admin/v1/groups", "DELETE /api/admin/v1/groups/{id:int}", "POST /api/v2/groups", "DELETE /api/v2/groups/{id:int}",
        "PUT /api/admin/v1/homepage/order", "PUT /api/admin/v1/homepage/widgets/{type}", "PUT /api/admin/v1/portal/mode",
        "PAGE /admin/avatars", "PAGE /admin/youtube", "PAGE /admin/logbook/sources/{Id:int}", "PAGE /admin/sso/plex",
        "PAGE /admin/plugins/bookmarks", "PAGE /admin/plugins/chat", "PAGE /admin/plugins/healthchecks", "PAGE /admin/plugins/invites", "PAGE /admin/plugins/shuckstop", "PAGE /admin/plugins/speedtest",
        "PATCH /api/admin/v1/settings/bookmarks", "PATCH /api/admin/v1/settings/chat", "PATCH /api/admin/v1/settings/profile-pictures", "PATCH /api/admin/v1/settings/speedtest",
        "POST /api/v2/plugins/bookmark/categories", "PUT /api/v2/plugins/bookmark/categories", "PUT /api/v2/plugins/bookmark/categories/{id:int}", "DELETE /api/v2/plugins/bookmark/categories/{id:int}",
        "POST /api/v2/plugins/bookmark/tabs", "PUT /api/v2/plugins/bookmark/tabs", "PUT /api/v2/plugins/bookmark/tabs/{id:int}", "DELETE /api/v2/plugins/bookmark/tabs/{id:int}",
        "POST /api/v2/image", "DELETE /api/v2/image/{image}", "POST /api/v2/news/{id}", "POST /api/v2/backup", "PUT /api/v2/database/journal/{option}",
        "POST /api/v2/plugins/manage/{plugin}", "DELETE /api/v2/plugins/manage/{plugin}", "POST /api/v2/themes/manage/{theme}", "DELETE /api/v2/themes/manage/{theme}",
        "POST /api/v2/plugins/php-mailer/email/send", "POST /api/v2/sso/jellyfin/plugin", "POST /api/v2/ping",
        "POST /api/v2/homepage/sabnzbd/queue/pause", "POST /api/v2/homepage/sabnzbd/queue/resume",
    };

    // The homepage apps' own pages, under /admin/homepage. None asks: a stored credential stays with its address.
    private static readonly string[] HomepagePages =
    [
        "adguard", "calendar", "couchpotato", "customhtml", "deluge", "donate", "emby", "embylivetv", "healthchecks", "homeassistant", "immich", "jackett", "jdownloader",
        "jellyfin", "jellystat", "lidarr", "monitorr", "netdata", "nextcloud", "nzbget", "octoprint", "ombi", "overseerr", "pihole", "plex", "prompage", "prowlarr",
        "qbittorrent", "radarr", "rss", "rtorrent", "sabnzbd", "ship", "sickrage", "sonarr", "speedtest", "tautulli", "trakt", "transmission", "unifi", "uptimekuma",
        "utorrent", "vaultwarden", "weather",
    ];

    // For everyone, for people's own account, or for whoever an app's settings let. A route that checks the level itself is
    // here too, so one for Admins belongs in ForAdmins and the lists above instead.
    private static readonly HashSet<string> NotForAdminsOnly = new(StringComparer.Ordinal)
    {
        "ANY /api/admin/v1/{**path}", "ANY /api/v2/{**path}", "ANY /api/v2/auth", "ANY /api/v2/auth-", "ANY /api/v2/auth-{group}", "ANY /api/v2/auth/{group}",
        "ANY /api/v2/auth/{group}/{type}", "ANY /api/v2/auth/{group}/{type}/{ips}", "ANY /api/v2/organizr-auth", "ANY /api/v2/organizr-auth/{group}",
        "ANY /api/v2/organizr-auth/{group}/{type}", "ANY /api/v2/organizr-auth/{group}/{type}/{ips}", "ANY /auth/check", "ANY /healthz", "ANY /healthz/ready",
        "DELETE /api/plugins/chat/messages/{id:long}", "DELETE /api/v2/2fa", "DELETE /api/v2/homepage/ombi/requests/{kind}/{id}",
        "DELETE /api/v2/homepage/overseerr/requests/{kind}/{id}", "DELETE /api/v2/plugins/invites/{code}", "DELETE /api/v2/token/{id}", "PAGE /", "PAGE /account",
        "PAGE /account/confirm", "PAGE /account/picture", "PAGE /account/preferences", "PAGE /account/security", "PAGE /account/sessions", "PAGE /Error",
        "PAGE /not-found", "PAGE /plugins/chat", "PAGE /plugins/speedtest", "PAGE /signin", "PAGE /signin/continue", "PAGE /signin/invite", "PAGE /signin/local",
        "PAGE /signin/recover", "PAGE /signin/register", "PAGE /signin/register/confirm", "PAGE /signin/reset", "PAGE /signout", "PAGE /sso/plex/continue",
        "PAGE /status/{Code:int}", "PAGE /tab/{Name}", "POST /account/picture/remove", "POST /account/picture/upload", "POST /account/plex/link",
        "POST /account/plex/unlink", "POST /account/security/sign-ins/link", "POST /account/security/sign-ins/save", "POST /account/security/sign-ins/unlink",
        "POST /announcements/{id:int}/dismiss", "POST /api/bar/theme", "POST /api/dock/changed", "POST /api/plugins/chat/messages",
        "POST /api/plugins/speedtest/empty", "POST /api/plugins/speedtest/results", "POST /api/v2/2fa", "POST /api/v2/2fa/{type}", "POST /api/v2/emby/register",
        "POST /api/v2/homepage/donate", "POST /api/v2/homepage/emby/metadata", "POST /api/v2/homepage/jackett/download", "POST /api/v2/homepage/jellyfin/metadata",
        "POST /api/v2/homepage/jellystat/metadata", "POST /api/v2/homepage/ombi/requests/{kind}/{id}", "POST /api/v2/homepage/ombi/requests/{kind}/{id}/approve",
        "POST /api/v2/homepage/ombi/requests/{kind}/{id}/available", "POST /api/v2/homepage/ombi/requests/{kind}/{id}/unavailable",
        "POST /api/v2/homepage/overseerr/requests/{kind}/{id}/{seasons?}", "POST /api/v2/homepage/overseerr/requests/{kind}/{id}/approve",
        "POST /api/v2/homepage/overseerr/requests/{kind}/{id}/available", "POST /api/v2/homepage/overseerr/requests/{kind}/{id}/pending",
        "POST /api/v2/homepage/overseerr/requests/{kind}/{id}/unavailable", "POST /api/v2/homepage/plex/metadata", "POST /api/v2/homepage/prowlarr/download",
        "POST /api/v2/homepage/scrape", "POST /api/v2/homepage/weather/coordinates", "POST /api/v2/login", "POST /api/v2/oidc/{provider}/backchannel-logout",
        "POST /api/v2/plex/register", "POST /api/v2/plugins/chat/message", "POST /api/v2/plugins/invites", "POST /api/v2/plugins/invites/{code}",
        "POST /api/v2/test/path", "POST /api/v2/token/validate", "POST /api/v2/users/lock", "POST /api/v2/users/recover", "POST /api/v2/users/register",
        "POST /api/v2/users/unlock", "POST /homepage/donate/checkout", "POST /homepage/jackett/download", "POST /homepage/ombi/manage", "POST /homepage/ombi/request",
        "POST /homepage/overseerr/manage", "POST /homepage/overseerr/request", "POST /homepage/prowlarr/download", "POST /homepage/sabnzbd/queue/{action}",
        "POST /signout", "PUT /api/v2/2fa", "PUT /api/v2/homepage/ombi/requests/{kind}/{id}/deny", "PUT /api/v2/homepage/overseerr/requests/{kind}/{id}/deny",
    };

    // Reading doesn't ask, and most of it is what the pages show. These sound like files or secrets, so a new one is looked
    // at: whether it hands out more than the page does, and to whom.
    private static readonly HashSet<string> HandsOut = new(StringComparer.Ordinal)
    {
        "GET /admin/audit/export", "GET /admin/oidc/entra/homeport-entra.cer", "GET /api/admin/v1/certificates", "GET /api/admin/v1/certificates/{id}",
        "GET /api/admin/v1/diagnostics", "GET /api/admin/v1/logbook/sources/{installId}", "GET /api/admin/v1/settings/backups", "GET /api/admin/v1/tokens", "GET /api/admin/v1/tokens/{id:int}",
        "GET /api/admin/v1/tokens/{id:int}/use", "GET /api/backups/exports/{ticket}", "GET /api/v2/backup", "GET /api/v2/backup/{filename}", "GET /api/v2/config",
        "GET /api/v2/config/search/{term}", "GET /api/v2/config/{item}", "GET /api/v2/database/journal", "GET /api/v2/log/{number?}/{trace_id?}",
        "GET /api/v2/update/download/{branch}",
    };

    // The connection tests, whichever apps there are.
    private static bool IsTest(string route) => route.StartsWith("POST /api/v2/test/", StringComparison.Ordinal);

    [Fact]
    public void Every_page_and_route_that_changes_something_is_in_one_of_the_lists()
    {
        using var factory = new HomePortFactory();
        var routes = Routes(factory, ForAdmins).Where(route => Changes(route) && !IsTest(route)).ToHashSet(StringComparer.Ordinal);
        var doesNotNeedIt = DoesNotNeedIt.Union(HomepagePages.Select(app => $"PAGE /admin/homepage/{app}")).ToHashSet(StringComparer.Ordinal);

        Assert.True(routes.Count > 100, $"Only {routes.Count} routes found");
        Assert.Empty(Asks.Intersect(doesNotNeedIt));
        Assert.Empty(routes.Except(Asks).Except(doesNotNeedIt).Order());
        // Gone ones leave the lists too.
        Assert.Empty(Asks.Union(doesNotNeedIt).Except(routes).Order());
    }

    [Fact]
    public void Every_other_route_that_changes_something_is_known()
    {
        using var factory = new HomePortFactory();
        var routes = Routes(factory, endpoint => !ForAdmins(endpoint))
            .Where(route => Changes(route) && !route.Contains(" /_blazor", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(routes.Except(NotForAdminsOnly).Order());
        Assert.Empty(NotForAdminsOnly.Except(routes).Order());
    }

    [Fact]
    public void Every_admin_route_that_sounds_like_files_or_secrets_is_known()
    {
        using var factory = new HomePortFactory();
        var routes = Routes(factory, endpoint => ForAdmins(endpoint) && !IsPage(endpoint))
            .Where(route => route.StartsWith("GET ", StringComparison.Ordinal) && FileOrSecret().IsMatch(route)).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(routes.Except(HandsOut).Order());
        Assert.Empty(HandsOut.Except(routes).Order());
    }

    private static IEnumerable<string> Routes(HomePortFactory factory, Func<RouteEndpoint, bool> which) =>
        factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(which)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"]).Select(method => Name(method, endpoint)));

    private static bool Changes(string route) =>
        !route.StartsWith("GET ", StringComparison.Ordinal) && !route.StartsWith("HEAD ", StringComparison.Ordinal) && !route.StartsWith("OPTIONS ", StringComparison.Ordinal);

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
        return IsPage(endpoint)
            ? method == "POST" ? $"PAGE {path}" : $"GET {path}"
            : $"{method} {path}";
    }

    private static bool IsPage(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Components.Endpoints.ComponentTypeMetadata>() is not null;

    [GeneratedRegex(@"backup|export|download|/log|config|token|key|secret|cert|\.cer$|journal|diagnostic", RegexOptions.IgnoreCase)]
    private static partial Regex FileOrSecret();
}
