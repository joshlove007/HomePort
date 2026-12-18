using HomePort.Data;
using HomePort.Integrations.AdGuard;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.AdGuard;

/// <summary>
/// AdGuard Home's Organizr-compatible routes: <c>GET /homepage/adguard/stats</c> (item gate) and the connection test
/// <c>POST /test/adguard</c> (level 1), both listed in docs/spec/api/index.md.
/// </summary>
internal static class AdGuardCompat
{
    public const string TestSucceeded = "API Connection succeeded";

    public const string UrlErrorMessage = "AdGuard Home response error - Check URL";

    public const string CredentialsErrorMessage = "AdGuard Home response error - Check Credentials";

    public const string ResponseErrorMessage = "AdGuard Home response error";

    public const string ConnectErrorMessage = "AdGuard Home connection error";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/adguard/stats", GetStatsAsync).WithWidgetErrors(AdGuardWidget.TypeId);
        api.MapPost("/test/adguard", TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(AdGuardWidget.TypeId);
    }

    /// <summary>
    /// <c>{"content": {"stats": {...}, "filtering": {"enabled", "rules"}}, "options": {...the card's switches}}</c>; the
    /// stats keep AdGuard Home's field names, top lists as <c>[{"domain": count}]</c>, without its client addresses.
    /// </summary>
    private static async Task<IResult> GetStatsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, AdGuardWidget.TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // A GET, but it calls AdGuard Home with the stored password: a page on another site mustn't make a visitor's
        // browser (which may carry the SameSite=None compat cookie) do that. Scripts and curl send no browser origin
        // headers and pass.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (settings, password) = await AdGuardSource.ReadSavedAsync(context!.Services, cancellationToken);
        var result = await AdGuardSource.LoadAsync(context.Services, settings, password, fresh: false, cancellationToken);
        return Failure(result) ?? OrganizrResponse.Success(new Dictionary<string, object?>
        {
            ["content"] = Content(result!.Stats!),
            ["options"] = new Dictionary<string, object?>
            {
                ["queries"] = settings.QueriesToggle,
                ["queriesBlocked"] = settings.QueriesBlockedToggle,
                ["percent"] = settings.PercentToggle,
                ["processing"] = settings.ProcessingToggle,
                ["domainList"] = settings.DomainListToggle,
                ["title"] = settings.HeaderToggle,
            },
        });
    }

    /// <summary>Asks the saved AdGuard Home, without the cached answer.</summary>
    private static async Task<IResult> TestAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (settings, password) = await AdGuardSource.ReadSavedAsync(http.RequestServices, cancellationToken);
        if (AdGuardSource.MissingSetting(settings) is not null)
        {
            return OrganizrResponse.Error("AdGuard Home URL is not defined", StatusCodes.Status422UnprocessableEntity);
        }

        var result = await AdGuardSource.LoadAsync(http.RequestServices, settings, password, fresh: true, cancellationToken);
        return Failure(result) ?? OrganizrResponse.Success(message: TestSucceeded);
    }

    private static IResult? Failure(AdGuardResult? result) => result?.Outcome switch
    {
        null => OrganizrResponse.Error(UrlErrorMessage, StatusCodes.Status409Conflict),
        AdGuardOutcome.Ok => null,
        AdGuardOutcome.CredentialsRejected => OrganizrResponse.Error(CredentialsErrorMessage, StatusCodes.Status409Conflict),
        AdGuardOutcome.Unreachable => OrganizrResponse.Error(ConnectErrorMessage, StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error(ResponseErrorMessage, StatusCodes.Status409Conflict),
    };

    private static Dictionary<string, object?> Content(AdGuardStats stats) => new()
    {
        ["stats"] = new Dictionary<string, object?>
        {
            ["num_dns_queries"] = stats.Queries,
            ["num_blocked_filtering"] = stats.BlockedFiltering,
            ["num_replaced_safebrowsing"] = stats.SafeBrowsing,
            ["num_replaced_safesearch"] = stats.SafeSearch,
            ["num_replaced_parental"] = stats.Parental,
            ["avg_processing_time"] = stats.AverageProcessingSeconds,
            ["top_queried_domains"] = TopList(stats.TopQueried),
            ["top_blocked_domains"] = TopList(stats.TopBlocked),
        },
        ["filtering"] = new Dictionary<string, object?> { ["enabled"] = stats.FilteringEnabled, ["rules"] = stats.FilterRules },
    };

    private static List<Dictionary<string, long>> TopList(IReadOnlyList<AdGuardDomain> domains) =>
        [.. domains.Select(d => new Dictionary<string, long> { [d.Domain] = d.Count })];
}
