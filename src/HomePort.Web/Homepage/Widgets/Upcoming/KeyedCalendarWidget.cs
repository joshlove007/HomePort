using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Arr;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>
/// The upcoming card of a <see cref="KeyedCalendarApp"/> (CouchPotato, SickRage): what its calendar has from today to
/// the end of the shared window. Its gate is Organizr's <c>homepage&lt;App&gt;Enabled</c> and <c>homepage&lt;App&gt;Auth</c>,
/// which also guard <c>/api/v2/homepage/&lt;app&gt;/calendar</c> and the app's <see cref="CalendarFeed"/>.
/// </summary>
public abstract class KeyedCalendarWidget : HomepageWidgetComponent
{
    public abstract KeyedCalendarApp App { get; }

    /// <summary>Whether Organizr has a <c>POST /api/v2/test/&lt;app&gt;</c> route for the app.</summary>
    internal virtual bool HasTestRoute => false;

    internal UpcomingText Text => new(App.Name, App.Items, $"{App.Name} didn't accept the API key.",
        $"{App.Name} has no API key for its server. Give one key per URL, in the same order.", $"{App.Name} servers");

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var saved = await KeyedCalendarSource.ReadSavedAsync(context, App);
        var (window, result) = await KeyedCalendarSource.CalendarAsync(context.Services, App, saved, context.Aborted);
        return UpcomingCard.Build(Text, window, result);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var saved = await KeyedCalendarSource.ReadSavedAsync(context, App);
        return KeyedCalendarSource.MissingSetting(App, saved.Settings, saved.Token);
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(App.Id);
        builder.Services.TryAddSingleton<ArrFeed>();
        builder.Services.AddSingleton(KeyedCalendarSource.Feed(App));
    }

    public override void MapCompat(RouteGroupBuilder api)
    {
        var app = App;
        api.MapGet($"/homepage/{app.Id}/calendar", (Delegate)((HttpContext http) => CalendarAsync(http, app))).WithWidgetErrors(app.Id);
        if (HasTestRoute)
        {
            api.MapPost($"/test/{app.Id}", (Delegate)((HttpContext http) => TestAsync(http, app)))
                .RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey().WithWidgetErrors(app.Id);
        }
    }

    /// <summary>The events of the calendar window as <see cref="CalendarEvent"/>s (the spec gives no payload), sorted by start.</summary>
    internal static async Task<IResult> CalendarAsync(HttpContext http, KeyedCalendarApp app)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, app.Id);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach the app: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var saved = await KeyedCalendarSource.ReadSavedAsync(context!, app);
        var (_, result) = await KeyedCalendarSource.CalendarAsync(http.RequestServices, app, saved, http.RequestAborted);
        return result.AnyOk ? OrganizrResponse.Success(result.Items) : Failed(app, result.Failure);
    }

    /// <summary>One uncached call to every saved server, answered as the *arr apps' test routes are.</summary>
    internal static async Task<IResult> TestAsync(HttpContext http, KeyedCalendarApp app)
    {
        http.Response.Headers.CacheControl = "no-store";
        var saved = await KeyedCalendarSource.ReadSavedAsync(http.RequestServices, app, http.RequestAborted);
        if (KeyedCalendarSource.MissingSetting(app, saved.Settings, saved.Token) is not null)
        {
            return OrganizrResponse.Error(ArrCompat.NotSetUp, StatusCodes.Status422UnprocessableEntity);
        }

        var result = await KeyedCalendarSource.TestAsync(http.RequestServices, app, saved.Settings, saved.Token, http.RequestAborted);
        return result.AnyOk && result.Failed == 0 ? OrganizrResponse.Success(message: ArrCompat.TestSucceeded)
            : result.Servers.Contains(ArrOutcome.Unreachable) ? OrganizrResponse.Error($"{app.Name} connection error", StatusCodes.Status500InternalServerError)
            : OrganizrResponse.Error(ArrCompat.NotSetUpCorrectly, StatusCodes.Status422UnprocessableEntity);
    }

    internal static IResult Failed(KeyedCalendarApp app, ArrOutcome outcome) => outcome switch
    {
        ArrOutcome.Rejected => OrganizrResponse.Error($"{app.Name} response error - Check API key", StatusCodes.Status409Conflict),
        ArrOutcome.NotConfigured => OrganizrResponse.Error($"{app.TokenKey} was not supplied", StatusCodes.Status422UnprocessableEntity),
        ArrOutcome.BadAnswer => OrganizrResponse.Error($"{app.Name} response error - Check URL", StatusCodes.Status500InternalServerError),
        _ => OrganizrResponse.Error($"{app.Name} connection error - Check URL", StatusCodes.Status500InternalServerError),
    };
}
