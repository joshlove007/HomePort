using HomePort.Web.Homepage;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's homepage routes (docs/spec/api/homepage.md): the image proxy here, and each widget's data routes,
/// which the widgets map themselves (<see cref="HomepageWidgetComponent.MapCompat"/>).
/// </summary>
internal static class HomepageCompatEndpoints
{
    public static void MapHomepageCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/homepage/image", HomepageImages.GetAsync);
        foreach (var widget in ((IEndpointRouteBuilder)api).ServiceProvider.GetRequiredService<HomepageWidgets>().All)
        {
            widget.Create().MapCompat(api);
        }

        Homepage.Widgets.Misc.YouTubeCompat.Map(api);
    }
}
