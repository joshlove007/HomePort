using HomePort.Web.Homepage.Widgets.MediaServer;

namespace HomePort.Web.Homepage.Widgets.Emby;

/// <summary>
/// The Emby card's hooks (docs/spec/homepage.md, row 15). The card's own data is empty: now playing and recently added
/// are regions with their own routes (<see cref="MediaEndpoints"/>), shared with the Jellyfin widget.
/// </summary>
public sealed partial class EmbyWidget
{
    public const string Type = "emby";

    public const string SettingsPagePath = "/admin/homepage/emby";

    internal static readonly MediaServerApp App = new EmbyApp();

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(new { });

    /// <summary>Organizr's not_empty check: <c>embyURL</c>, <c>embyToken</c>.</summary>
    public override Task<string?> MissingSettingAsync(HomepageWidgetContext context) => App.MissingSettingAsync(context.Services, context.Aborted);

    public override void AddServices(WebApplicationBuilder builder) => MediaServerSetup.AddServices(builder, App);

    public override void MapEndpoints(IEndpointRouteBuilder app) => MediaEndpoints.MapHomePort(app, App);

    public override void MapCompat(RouteGroupBuilder api) => MediaEndpoints.MapCompat(api, App);

    public override Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context) => MediaImages.LoadAsync(App, request, context);

    public override Task<bool> CanServeCachedImageAsync(HomepageImageRequest request, HomepageWidgetContext context) => MediaImages.CanServeCachedAsync(App, request, context);

    public override Task<string?> ImageCacheScopeAsync(HomepageWidgetContext context) => MediaImages.CacheScopeAsync(App, context);
}
