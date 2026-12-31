using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Speedtest;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Plugins.Speedtest;
using SpeedtestSettings = HomePort.Integrations.Speedtest.SpeedtestSettings;
using PluginSettings = HomePort.Web.Plugins.Speedtest.SpeedtestSettings;

namespace HomePort.Web.Homepage.Widgets.Speedtest;

/// <summary>
/// The Speedtest card (docs/spec/homepage.md, "Speedtest"): the latest result from Speedtest-Tracker
/// (<c>GET {url}/api/speedtest/latest</c>) and Organizr's <c>/api/v2/homepage/speedtest/data</c>. Without a tracker
/// URL, and only on HomePort's own card, it shows the Speedtest plugin's stored results instead: the caller's own, and
/// only for callers the plugin itself lets run the test (the plugin keeps history per person and never shows anyone
/// else's).
/// </summary>
public partial class SpeedtestWidget
{
    public const string WidgetType = "speedtest";

    public const string SettingsPath = "/admin/homepage/speedtest";

    public const string SettingsSection = "homepage.speedtest";

    /// <summary>Organizr's message for both a failed answer (409) and no answer (500).</summary>
    public const string ConnectionError = "SpeedTest connection error";

    /// <summary>How many of the caller's plugin results the card reads: the chart's length.</summary>
    public const int PluginResults = SpeedtestFeed.MaxHistory;

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var settings = await ReadSavedAsync(context);
        if (SpeedtestFeed.ServerFor(settings) is null)
        {
            // Checked again here rather than trusting the gate's earlier read: no plugin access, no results.
            var results = await PluginCallerAsync(context) is { } userId
                ? await SpeedtestHistory.ForUserAsync(context.Services.GetRequiredService<HomePortDb>(), userId, PluginResults, context.Aborted)
                : [];
            return SpeedtestView.PluginCard(settings, results);
        }

        var reading = await ReadAsync(context, settings);
        return reading is { Outcome: SpeedtestOutcome.Ok, Body: { } body }
            ? SpeedtestView.Card(settings, body, reading.History)
            // Turned into a 502 "Speedtest couldn't be reached." by the data route.
            : throw new HttpRequestException("Speedtest-Tracker had no result.");
    }

    /// <summary>
    /// Set up when there's a tracker URL, or the Speedtest plugin is on and this caller may use it (signed in, within
    /// the plugin's group). For anyone else the card stays hidden and its routes answer 422 for the URL.
    /// </summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        SpeedtestFeed.ServerFor(await ReadSavedAsync(context)) is not null || await PluginCallerAsync(context) is not null
            ? null
            : "speedtestURL";

    /// <summary>Without a tracker the card shows the Speedtest plugin's results, which HomePort keeps itself.</summary>
    public override async Task<bool> ReadsAppAsync(HomepageWidgetContext context) =>
        SpeedtestFeed.ServerFor(await ReadSavedAsync(context)) is not null;

    /// <summary>The settings as the gate read them (<see cref="HomepageWidgetContext.SnapshotAsync"/>): the tracker the card then calls.</summary>
    internal static Task<SpeedtestSettings> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => context.GetSettingsAsync<SpeedtestSettings>());

    /// <summary>The caller's user id when the Speedtest plugin is on and lets them run the test, else null.</summary>
    internal static async Task<int?> PluginCallerAsync(HomepageWidgetContext context)
    {
        var plugin = await context.Services.GetRequiredService<SettingsStore>().GetAsync<PluginSettings>(PluginSettings.Section, context.Aborted);
        var caller = CurrentUser.From(context.Http);
        return SpeedtestAccess.Check(plugin, caller) == SpeedtestAccessResult.Allowed ? caller.Id : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(SpeedtestFeed.ClientName);
        builder.Services.AddSingleton<SpeedtestFeed>();
    }

    public override void MapCompat(RouteGroupBuilder api) => api.MapGet("/homepage/speedtest/data", (Delegate)GetCompatDataAsync).WithWidgetErrors(WidgetType);

    /// <summary>
    /// <c>GET /api/v2/homepage/speedtest/data</c>: the item gate, then the tracker's latest result in Organizr's shape.
    /// A failed answer is 409 and no answer 500, both <see cref="ConnectionError"/>. The spec makes this route the
    /// tracker's only (the plugin is "unrelated"), so without a URL it's 422 even when the plugin is on.
    /// </summary>
    internal static async Task<IResult> GetCompatDataAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, WidgetType);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        var settings = await ReadSavedAsync(context!);
        if (SpeedtestFeed.ServerFor(settings) is null)
        {
            return OrganizrResponse.Error("speedtestURL was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var reading = await ReadAsync(context!, settings);
        return reading switch
        {
            { Outcome: SpeedtestOutcome.Ok, Body: { } body } => OrganizrResponse.Success(SpeedtestView.Compat(settings, body)),
            { Outcome: SpeedtestOutcome.BadAnswer } => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
        };
    }

    private static Task<SpeedtestReading> ReadAsync(HomepageWidgetContext context, SpeedtestSettings settings)
    {
        // Callers checked the URL already, on the settings the gate read.
        var server = SpeedtestFeed.ServerFor(settings) ?? throw new HttpRequestException("Speedtest-Tracker isn't set up.");
        return context.Services.GetRequiredService<SpeedtestFeed>()
            .GetAsync(context.Services.GetRequiredService<IntegrationClients>(), server, context.Aborted);
    }
}
