using HomePort.Data;
using HomePort.Integrations.Pihole;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Pihole;

/// <summary>
/// Pi-hole's Organizr-compatible routes: <c>GET /homepage/pihole/stats</c> (item gate) and the connection test
/// <c>POST /test/pihole</c> (level 1), both listed in docs/spec/api/index.md.
/// </summary>
internal static class PiholeCompat
{
    public const string TestSucceeded = "API Connection succeeded";

    public const string UrlErrorMessage = "Pi-hole response error - Check URL";

    public const string CredentialsErrorMessage = "Pi-hole response error - Check Credentials";

    public const string ResponseErrorMessage = "Pi-hole response error";

    public const string ConnectErrorMessage = "Pi-hole connection error";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/pihole/stats", GetStatsAsync).WithWidgetErrors(PiholeWidget.TypeId);
        api.MapPost("/test/pihole", TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(PiholeWidget.TypeId);
    }

    /// <summary>
    /// <c>{"content": [{"name", "queries", "clients", "gravity", "top_blocked"}, ...], "options": {"combine", "title"}}</c>,
    /// one entry per configured Pi-hole, with the summary fields Pi-hole v6 names that way.
    /// </summary>
    private static async Task<IResult> GetStatsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, PiholeWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // A GET, but it signs in to Pi-hole: a page on another site mustn't make a visitor's browser (which may carry the
        // SameSite=None compat cookie) do that. Scripts and curl send no browser origin headers and pass.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, token) = await PiholeSource.ReadSavedAsync(context!.Services, cancellationToken);
        var results = await PiholeSource.LoadAsync(context.Services, settings, token, fresh: false, cancellationToken);
        return Failure(results) ?? OrganizrResponse.Success(new Dictionary<string, object?>
        {
            ["content"] = results!.Select(r => Content(r.Name, r.Result.Stats!)).ToList(),
            ["options"] = new Dictionary<string, object?> { ["combine"] = settings.Combine, ["title"] = settings.HeaderToggle },
        });
    }

    /// <summary>Asks each saved Pi-hole with its own new session, which is logged out again.</summary>
    private static async Task<IResult> TestAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (settings, token) = await PiholeSource.ReadSavedAsync(http.RequestServices, cancellationToken);
        if (PiholeSource.MissingSetting(settings) is not null)
        {
            return OrganizrResponse.Error("Pi-hole URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        var results = await PiholeSource.LoadAsync(http.RequestServices, settings, token, fresh: true, cancellationToken);
        return Failure(results) ?? OrganizrResponse.Success(message: TestSucceeded);
    }

    /// <summary>The error for the first Pi-hole that didn't work, or null when all did.</summary>
    private static IResult? Failure(IReadOnlyList<PiholeServerResult>? results)
    {
        if (results is null)
        {
            return OrganizrResponse.Error(UrlErrorMessage, StatusCodes.Status409Conflict);
        }

        return results.FirstOrDefault(r => r.Result.Outcome != PiholeOutcome.Ok)?.Result.Outcome switch
        {
            null => null,
            PiholeOutcome.CredentialsRejected => OrganizrResponse.Error(CredentialsErrorMessage, StatusCodes.Status409Conflict),
            PiholeOutcome.Unreachable => OrganizrResponse.Error(ConnectErrorMessage, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ResponseErrorMessage, StatusCodes.Status409Conflict),
        };
    }

    private static Dictionary<string, object?> Content(string name, PiholeStats stats) => new()
    {
        ["name"] = name,
        ["queries"] = new Dictionary<string, object?>
        {
            ["total"] = stats.Total,
            ["blocked"] = stats.Blocked,
            ["percent_blocked"] = Math.Round(stats.PercentBlocked, 2),
            ["unique_domains"] = stats.UniqueDomains,
        },
        ["clients"] = new Dictionary<string, object?> { ["active"] = stats.ActiveClients },
        ["gravity"] = new Dictionary<string, object?> { ["domains_being_blocked"] = stats.DomainsOnBlocklist, ["last_update"] = stats.GravityUpdated },
        ["top_blocked"] = stats.TopBlocked.Select(d => new Dictionary<string, object?> { ["domain"] = d.Domain, ["count"] = d.Count }).ToList(),
    };
}
