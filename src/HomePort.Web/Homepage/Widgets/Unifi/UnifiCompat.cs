using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.UniFi;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Unifi;

/// <summary>
/// UniFi's Organizr-compatible routes: <c>GET /homepage/unifi/data</c> (docs/spec/api/homepage.md) and the connection
/// tests <c>POST /test/unifi</c> and <c>POST /test/unifi/site</c> (docs/spec/api/settings.md).
/// </summary>
internal static class UnifiCompat
{
    public const string TestSucceeded = "API Connection succeeded";

    public static void MapUnifiCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/homepage/unifi/data", GetDataAsync).WithWidgetErrors("unifi");
        api.MapPost("/test/unifi", TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors("unifi");
        api.MapPost("/test/unifi/site", SitesAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors("unifi");
    }

    private static async Task<IResult> GetDataAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, "unifi");
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach the controller: a browser must be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return NotThisRoute(http);
        }

        var (settings, password) = await UnifiConnect.LoadSavedAsync(context!);
        if (UnifiConnect.MissingSetting(settings, password) is { } missing)
        {
            return OrganizrResponse.Error($"{missing} was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var result = await UnifiConnect.HealthAsync(http.RequestServices, settings, password!, fresh: false, cancellationToken);
        return ToCompat(result, body => OrganizrResponse.Success(new Dictionary<string, object> { ["content"] = new Dictionary<string, JsonElement> { ["unifi"] = body } }));
    }

    private static async Task<IResult> TestAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (settings, password, failure) = await CheckTestAsync(http, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        var result = await UnifiConnect.HealthAsync(http.RequestServices, settings, password!, fresh: true, cancellationToken);
        return ToCompat(result, _ => OrganizrResponse.Success(message: TestSucceeded));
    }

    private static async Task<IResult> SitesAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (settings, password, failure) = await CheckTestAsync(http, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        var result = await UnifiConnect.SitesAsync(http.RequestServices, settings, password!, cancellationToken);
        return ToCompat(result, body => OrganizrResponse.Success(body));
    }

    /// <summary>
    /// The tests' gate: the caller meets the item's group (<c>homepageUnifiAuth</c>, 1 when there's no item yet) and the
    /// settings are filled in. Unlike the data route, the item doesn't have to be switched on.
    /// </summary>
    private static async Task<(UnifiSettings Settings, string? Password, IResult? Failure)> CheckTestAsync(HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        // The item's group, the settings and the password from one snapshot, so the check and the call belong together.
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var (item, settings, password) = await SettingsSnapshot.ReadAsync(db, async () =>
        {
            var (saved, stored) = await UnifiConnect.LoadSavedAsync(http.RequestServices, cancellationToken);
            return (await HomepageGate.FindItemAsync(db, "unifi", cancellationToken), saved, stored);
        }, cancellationToken);
        if (!GroupLevels.Allows(CompatCaller.From(http).GroupId, item?.RequiredGroupId ?? GroupLevels.CoAdmin))
        {
            return (new UnifiSettings(), null, OrganizrResponse.Error(HomepageGate.NotApprovedMessage, StatusCodes.Status401Unauthorized));
        }

        return UnifiConnect.MissingSetting(settings, password) is { } missing
            ? (settings, null, OrganizrResponse.Error($"{missing} was not supplied", StatusCodes.Status422UnprocessableEntity))
            : (settings, password, null);
    }

    private static IResult ToCompat(UnifiResult result, Func<JsonElement, IResult> success) => result.Outcome switch
    {
        UnifiOutcome.Ok when result.Body is { } body => success(body),
        UnifiOutcome.BadUrl => OrganizrResponse.Error("Unifi response error - Check URL", StatusCodes.Status409Conflict),
        UnifiOutcome.CredentialsRejected => OrganizrResponse.Error("Unifi response error - Check Credentials", StatusCodes.Status409Conflict),
        UnifiOutcome.NotOnUnifiOs => OrganizrResponse.Error("Unifi OS does not support Multi Site", StatusCodes.Status500InternalServerError),
        UnifiOutcome.Unreachable => OrganizrResponse.Error("Unifi connection error", StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error("Unifi response error", StatusCodes.Status409Conflict),
    };

    private static IResult NotThisRoute(HttpContext http) =>
        OrganizrResponse.Error($"Not authorized for current Route: {http.Request.PathBase}{http.Request.Path}", StatusCodes.Status401Unauthorized);
}
