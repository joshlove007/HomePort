using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.EmbyLiveTv;

/// <summary>
/// The Emby Live TV card (docs/spec/homepage.md, row 17): what Emby is recording now, what's scheduled and what it
/// recorded last, with the Emby widget's server and API key.
/// </summary>
public sealed partial class EmbyLiveTvWidget
{
    public const string TypeId = "embylivetvtracker";

    public const string SettingsPagePath = "/admin/homepage/embylivetv";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (saved, reading) = await EmbyLiveTvFeed.LoadAsync(context);
        var time = context.Services.GetRequiredService<TimeProvider>();
        return EmbyLiveTvCard.Build(reading, saved.Settings, time.GetUtcNow(), time.LocalTimeZone);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        EmbyLiveTvFeed.MissingSetting(await EmbyLiveTvFeed.ReadSavedAsync(context));

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(EmbyLiveTvFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<LiveTvReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/embyLiveTVTracker/stats", (Delegate)((HttpContext http) => DataAsync(http, stats: true))).WithWidgetErrors(TypeId);
        api.MapGet("/homepage/embyLiveTVTracker/activity", (Delegate)((HttpContext http) => DataAsync(http, stats: false))).WithWidgetErrors(TypeId);
        api.MapPost("/test/embyLiveTVTracker", (Delegate)TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(TypeId);
    }

    /// <summary>The spec gives no payloads: <see cref="EmbyLiveTvCard.Stats"/> and <see cref="EmbyLiveTvCard.ActivityData"/>.</summary>
    internal static async Task<IResult> DataAsync(HttpContext http, bool stats)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach Emby: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (saved, reading) = await EmbyLiveTvFeed.LoadAsync(context!);
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        return reading.Outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(stats ? EmbyLiveTvCard.Stats(reading, saved.Settings, now) : EmbyLiveTvCard.ActivityData(reading, saved.Settings, now)),
            UpstreamOutcome.Refused => OrganizrResponse.Error("Emby response error - Check API key", StatusCodes.Status409Conflict),
            UpstreamOutcome.BadAnswer => OrganizrResponse.Error("Emby response error - Check URL", StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error("Emby connection error - Check URL", StatusCodes.Status500InternalServerError),
        };
    }

    /// <summary>One uncached call to Live TV's info with the saved Emby connection, answered as the other test routes are.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (outcome, _) = await EmbyLiveTvAdmin.ProbeAsync(http.RequestServices, http.RequestAborted);
        return outcome switch
        {
            null => OrganizrResponse.Error("URL and/or Token not setup", StatusCodes.Status422UnprocessableEntity),
            UpstreamOutcome.Ok => OrganizrResponse.Success(message: "API Connection succeeded"),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error("Emby connection error", StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error("URL and/or Token not setup correctly", StatusCodes.Status422UnprocessableEntity),
        };
    }
}
