using HomePort.Web.Homepage;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's homepage routes (docs/spec/api/homepage.md): the image proxy here, and each widget's data routes,
/// which the widgets map themselves (<see cref="HomepageWidgetComponent.MapCompat"/>).
/// </summary>
internal static class HomepageCompatEndpoints
{
    public const string ScrapeDisabled = "Scrape is disabled: HomePort doesn't fetch URLs for callers";

    public static void MapHomepageCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/homepage/image", HomepageImages.GetAsync).WithCompatQuery("source", "img", "height", "width", "type", "key");

        // A Later route (docs/spec/api/index.md) stubbed with 501: fetching any URL a caller names is a request forgery
        // risk, and the spec doesn't narrow it down enough to offer safely. The body is never read.
        api.MapPost("/homepage/scrape", () => OrganizrResponse.Error(ScrapeDisabled, StatusCodes.Status501NotImplemented));
        foreach (var widget in ((IEndpointRouteBuilder)api).ServiceProvider.GetRequiredService<HomepageWidgets>().All)
        {
            widget.Create().MapCompat(api);
        }

        Homepage.Widgets.Misc.YouTubeCompat.Map(api);
    }
}
