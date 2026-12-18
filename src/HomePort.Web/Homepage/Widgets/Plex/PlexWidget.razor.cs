using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>The Plex card's hooks: its data, its setup check, its routes and its artwork.</summary>
public sealed partial class PlexWidget
{
    public const string Type = "plex";

    public const string SettingsPagePath = "/admin/homepage/plex";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context) => await PlexEndpoints.CardAsync(context);

    /// <summary>Organizr's not_empty check: <c>plexURL</c>, <c>plexToken</c>, <c>plexID</c>.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var settings = await context.GetSettingsAsync<PlexSettings>();
        var secrets = context.Services.GetRequiredService<SecretStore>();
        return IntegrationServer.Create(settings.Url) is null ? "plexURL"
            : string.IsNullOrEmpty(await secrets.GetAsync(PlexSettings.TokenSecret, context.Aborted)) ? "plexToken"
            : string.IsNullOrEmpty(await secrets.GetAsync(PlexSettings.MachineIdSecret, context.Aborted)) ? "plexID"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(PlexSource.ClientName);
        builder.Services.AddSingleton<PlexImageAccess>();
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => PlexEndpoints.MapHomePort(app);

    public override void MapCompat(RouteGroupBuilder api) => PlexEndpoints.MapCompat(api);

    /// <summary>
    /// Artwork from the configured server only: <c>img</c> must be one of Plex's own artwork paths, the caller must be
    /// allowed at least one of the card's blocks, and the item or playlist it belongs to must be one the card would show
    /// (see <see cref="PlexImageAccess"/>). Anything else is refused, which is final: no cached copy is served either.
    /// The token is added here, on the server.
    /// </summary>
    public override async Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context)
    {
        var source = await OpenAllowedAsync(request, context) ?? throw new HomepageImageRefusedException();
        return await source.Client.GetPhotoAsync(source.Token, request.Image, request.Width, request.Height, context.Aborted);
    }

    /// <summary>The same rules for a cached copy, so a library excluded later or a playlist made private stops showing at once.</summary>
    public override async Task<bool> CanServeCachedImageAsync(HomepageImageRequest request, HomepageWidgetContext context) =>
        await OpenAllowedAsync(request, context) is not null;

    /// <summary>The server (normalized URL and machine id): artwork cached from a previous server is never served for this one.</summary>
    public override async Task<string?> ImageCacheScopeAsync(HomepageWidgetContext context)
    {
        var settings = await context.GetSettingsAsync<PlexSettings>();
        var machineId = await context.Services.GetRequiredService<SecretStore>().GetAsync(PlexSettings.MachineIdSecret, context.Aborted);
        return $"{IntegrationServer.Create(settings.Url)?.BaseUri}\n{machineId}";
    }

    /// <summary>The server, when the caller may have this image; null when they may not.</summary>
    private static async Task<PlexSource?> OpenAllowedAsync(HomepageImageRequest request, HomepageWidgetContext context)
    {
        var settings = await context.GetSettingsAsync<PlexSettings>();
        if (!PlexClient.IsImagePath(request.Image) || !PlexAccess.AllowsAny(settings, context.CallerGroupId))
        {
            return null;
        }

        var source = await PlexSource.OpenAsync(context.Services, settings, 0, context.Aborted);
        return await context.Services.GetRequiredService<PlexImageAccess>().AllowsAsync(source, request.Image, context.CallerGroupId, context.Aborted)
            ? source
            : null;
    }
}