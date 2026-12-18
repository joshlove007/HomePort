using HomePort.Web.Homepage.Widgets.MediaServer;

namespace HomePort.Web.Homepage.Widgets.Jellyfin;

/// <summary>
/// The Jellyfin card's hooks (docs/spec/homepage.md, row 16). The card's own data is empty: now playing and recently
/// added are regions with their own routes (<see cref="MediaEndpoints"/>), shared with the Emby widget.
/// </summary>
public sealed partial class JellyfinWidget
{
    public const string Type = "jellyfin";

    public const string SettingsPagePath = "/admin/homepage/jellyfin";

    internal static readonly MediaServerApp App = new JellyfinApp();

    public override Task<object?> LoadAsync(HomepageWidgetContext context) => Task.FromResult<object?>(new { });

    /// <summary>Organizr's not_empty check: <c>jellyfinURL</c>, <c>jellyfinToken</c> (the single sign-on ones).</summary>
    public override Task<string?> MissingSettingAsync(HomepageWidgetContext context) => App.MissingSettingAsync(context.Services, context.Aborted);

    public override void AddServices(WebApplicationBuilder builder) => MediaServerSetup.AddServices(builder, App);

    public override void MapEndpoints(IEndpointRouteBuilder app) => MediaEndpoints.MapHomePort(app, App);

    public override void MapCompat(RouteGroupBuilder api) => MediaEndpoints.MapCompat(api, App);

    public override Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context) => MediaImages.LoadAsync(App, request, context);

    public override Task<bool> CanServeCachedImageAsync(HomepageImageRequest request, HomepageWidgetContext context) => MediaImages.CanServeCachedAsync(App, request, context);

    public override Task<string?> ImageCacheScopeAsync(HomepageWidgetContext context) => MediaImages.CacheScopeAsync(App, context);
}
