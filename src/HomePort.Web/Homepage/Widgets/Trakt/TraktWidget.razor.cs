using HomePort.Integrations;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Upcoming;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>
/// The Trakt card (docs/spec/homepage.md, row 14): what's coming up on the linked account's calendar. The account is
/// linked by an admin through <c>/api/v2/oauth/trakt</c> (<see cref="TraktOAuth"/>); its tokens stay on the server.
/// </summary>
public sealed partial class TraktWidget
{
    public const string TypeId = "trakt";

    public const string SettingsPagePath = "/admin/homepage/trakt";

    internal static readonly UpcomingText Text = new("Trakt", "episodes or movies",
        "Trakt didn't accept the linked account. Connect it again on the Trakt settings page.", "Connect a Trakt account.", "Trakt calendars");

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (window, result) = await TraktFeed.CalendarAsync(context);
        return UpcomingCard.Build(Text, window, result);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context) =>
        TraktFeed.MissingSetting(await TraktFeed.ReadSavedAsync(context));

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(TraktFeed.ClientName);
        builder.Services.AddSingleton<UpstreamCache<TraktReading>>();
        builder.Services.AddSingleton<TraktTokenKeeper>();
        builder.Services.AddSingleton<TraktLinkStates>();
        builder.Services.AddSingleton(TraktFeed.Feed);
    }

    public override void MapCompat(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/trakt/calendar", (Delegate)CalendarAsync).WithWidgetErrors(TypeId);
        TraktOAuth.Map(api);
    }

    /// <summary>The events of the Trakt window as <see cref="CalendarEvent"/>s (the spec gives no payload), sorted by start.</summary>
    internal static async Task<IResult> CalendarAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, TypeId);
        if (failure is not null)
        {
            return failure.ToCompatResult();
        }

        // Each call can reach Trakt: a browser has to be on HomePort's own pages to make one.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return CompatFormKey.NotAuthorized(http.Request);
        }

        var (_, result) = await TraktFeed.CalendarAsync(context!);
        return result.AnyOk ? OrganizrResponse.Success(result.Items) : result.Failure switch
        {
            ArrOutcome.Rejected => OrganizrResponse.Error("Trakt response error - Connect the account again", StatusCodes.Status409Conflict),
            ArrOutcome.BadAnswer => OrganizrResponse.Error("Trakt response error", StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error("Trakt connection error", StatusCodes.Status500InternalServerError),
        };
    }
}
