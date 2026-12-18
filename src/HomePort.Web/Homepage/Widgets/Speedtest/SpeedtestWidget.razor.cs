using HomePort.Integrations;
using HomePort.Integrations.Speedtest;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Speedtest;

/// <summary>
/// The Speedtest card (docs/spec/homepage.md, "Speedtest"): the latest result from Speedtest-Tracker
/// (<c>GET {url}/api/speedtest/latest</c>) and Organizr's <c>/api/v2/homepage/speedtest/data</c>.
/// </summary>
public partial class SpeedtestWidget
{
    public const string WidgetType = "speedtest";

    public const string SettingsPath = "/admin/homepage/speedtest";

    public const string SettingsSection = "homepage.speedtest";

    /// <summary>Organizr's message for both a failed answer (409) and no answer (500).</summary>
    public const string ConnectionError = "SpeedTest connection error";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var settings = await context.GetSettingsAsync<SpeedtestSettings>();
        var reading = await ReadAsync(context, settings);
        return reading is { Outcome: SpeedtestOutcome.Ok, Body: { } body }
            ? SpeedtestView.Card(settings, body, reading.History)
            // Turned into a 502 "Speedtest couldn't be reached." by the data route.
            : throw new HttpRequestException("Speedtest-Tracker had no result.");
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        SpeedtestFeed.ServerFor(await context.GetSettingsAsync<SpeedtestSettings>()) is null ? "speedtestURL" : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(SpeedtestFeed.ClientName);
        builder.Services.AddSingleton<SpeedtestFeed>();
    }

    public override void MapCompat(RouteGroupBuilder api) => api.MapGet("/homepage/speedtest/data", (Delegate)GetCompatDataAsync);

    /// <summary>
    /// <c>GET /api/v2/homepage/speedtest/data</c>: the item gate, then the tracker's latest result in Organizr's shape.
    /// A failed answer is 409 and no answer 500, both <see cref="ConnectionError"/>.
    /// </summary>
    internal static async Task<IResult> GetCompatDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, WidgetType);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var settings = await context!.GetSettingsAsync<SpeedtestSettings>();
        var reading = await ReadAsync(context, settings);
        return reading switch
        {
            { Outcome: SpeedtestOutcome.Ok, Body: { } body } => OrganizrResponse.Success(SpeedtestView.Compat(settings, body)),
            { Outcome: SpeedtestOutcome.BadAnswer } => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
        };
    }

    private static Task<SpeedtestReading> ReadAsync(HomepageWidgetContext context, SpeedtestSettings settings)
    {
        // The gate already checked the URL; a change between the two reads counts as not set up.
        var server = SpeedtestFeed.ServerFor(settings) ?? throw new HttpRequestException("Speedtest-Tracker isn't set up.");
        return context.Services.GetRequiredService<SpeedtestFeed>()
            .GetAsync(context.Services.GetRequiredService<IntegrationClients>(), server, context.Aborted);
    }
}
