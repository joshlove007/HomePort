using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.JellyStat;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.JellyStat;

/// <summary>
/// The JellyStat card (docs/spec/homepage.md, row 18): HomePort's own lists of JellyStat's statistics, or (display
/// mode <c>iframe</c>) JellyStat's page inside the card.
/// </summary>
public sealed partial class JellyStatWidget
{
    public const string TypeId = "jellystat";

    public const string SettingsPagePath = "/admin/homepage/jellystat";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var saved = await JellyStatFeed.ReadSavedAsync(context);
        if (saved.Settings.IsIframe)
        {
            return JellyStatCard.Iframe(saved.Settings);
        }

        var (_, reading) = await JellyStatFeed.LoadAsync(context);
        var time = context.Services.GetRequiredService<TimeProvider>();
        return JellyStatCard.Build(reading, saved.Settings, time.GetUtcNow(), time.LocalTimeZone);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        JellyStatFeed.MissingSetting(await JellyStatFeed.ReadSavedAsync(context));

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(JellyStatFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<JellyStatReading>>();
    }

    public override void MapCompat(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/jellystat", (Delegate)DataAsync).WithWidgetErrors(TypeId);
        api.MapPost("/homepage/jellystat/metadata", (Delegate)MetadataAsync).WithWidgetErrors(TypeId);
        api.MapPost("/test/jellystat", (Delegate)TestAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(TypeId);
    }

    /// <summary>The statistics (<see cref="JellyStatCard.Compat"/>); in iframe mode only the frame's address and size.</summary>
    internal static async Task<IResult> DataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var saved = await JellyStatFeed.ReadSavedAsync(context!);
        if (saved.Settings.IsIframe)
        {
            return OrganizrResponse.Success(JellyStatCard.Iframe(saved.Settings));
        }

        // Each call can reach JellyStat: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (_, reading) = await JellyStatFeed.LoadAsync(context!);
        return reading.Outcome == UpstreamOutcome.Ok ? OrganizrResponse.Success(JellyStatCard.Compat(reading, saved.Settings)) : Failed(reading.Outcome);
    }

    /// <summary>
    /// One item's name and play counts by its <c>id</c> (JSON or form body; <c>key</c> is read too). Uncached: an item
    /// is asked for when someone opens it.
    /// </summary>
    internal static async Task<IResult> MetadataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var sent = await CompatBody.ReadAsync(http.Request);
        var id = sent.Text("id") ?? sent.Text("key");
        if (!JellyStatFeed.IsItemId(id))
        {
            return OrganizrResponse.Error("id was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var saved = await JellyStatFeed.ReadSavedAsync(context!);
        if (saved.Settings.Server() is not { } server || string.IsNullOrEmpty(saved.ApiKey))
        {
            return OrganizrResponse.Error("jellyStatApikey was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var answer = await http.RequestServices.GetRequiredService<IntegrationClients>().Create<JellyStatClient>(JellyStatFeed.ClientName, server)
                .GetItemDetailsAsync(saved.ApiKey, id!, http.RequestAborted);
            return answer.IsRejected ? Failed(UpstreamOutcome.Refused)
                : answer.Body is { } body && JellyStatCard.Metadata(body) is { } item ? OrganizrResponse.Success(item)
                : Failed(UpstreamOutcome.BadAnswer);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            return Failed(UpstreamOutcome.Unreachable);
        }
    }

    /// <summary>One uncached call with the saved settings, answered as the other test routes are.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var saved = await JellyStatFeed.ReadSavedAsync(http.RequestServices, http.RequestAborted);
        if (saved.Settings.Server() is not { } server || string.IsNullOrEmpty(saved.ApiKey))
        {
            return OrganizrResponse.Error("URL and/or Token not setup", StatusCodes.Status422UnprocessableEntity);
        }

        var outcome = await JellyStatAdmin.ProbeAsync(http.RequestServices, server, saved.ApiKey, http.RequestAborted);
        return outcome switch
        {
            UpstreamOutcome.Ok => OrganizrResponse.Success(message: "API Connection succeeded"),
            UpstreamOutcome.Unreachable => OrganizrResponse.Error("JellyStat connection error", StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error("URL and/or Token not setup correctly", StatusCodes.Status422UnprocessableEntity),
        };
    }

    private static IResult Failed(UpstreamOutcome outcome) => outcome switch
    {
        UpstreamOutcome.Refused => OrganizrResponse.Error("JellyStat response error - Check API key", StatusCodes.Status409Conflict),
        UpstreamOutcome.BadAnswer => OrganizrResponse.Error("JellyStat response error - Check URL", StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error("JellyStat connection error - Check URL", StatusCodes.Status500InternalServerError),
    };
}
