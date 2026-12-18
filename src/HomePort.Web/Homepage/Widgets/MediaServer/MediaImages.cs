using HomePort.Data;
using HomePort.Integrations.MediaServer;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// Artwork for <c>/api/v2/homepage/image?source=jellyfin|emby</c>: <c>img</c> is an item id, the caller must be allowed
/// a block, and the library account must see the item (<see cref="MediaLibraryAccess"/>). Anything else is refused,
/// which is final. The API key is added here, on the server; the image comes only from the configured server.
/// </summary>
internal static class MediaImages
{
    public static async Task<byte[]?> LoadAsync(MediaServerApp app, HomepageImageRequest request, HomepageWidgetContext context)
    {
        var source = await OpenAllowedAsync(app, request, context) ?? throw new HomepageImageRefusedException();
        return await source.Client.GetImageAsync(source.Auth, request.Image, request.ImageType ?? "Primary", request.Width, request.Height, context.Aborted);
    }

    /// <summary>The same rules for a cached copy, so an item the account loses access to stops showing at once.</summary>
    public static async Task<bool> CanServeCachedAsync(MediaServerApp app, HomepageImageRequest request, HomepageWidgetContext context) =>
        await OpenAllowedAsync(app, request, context) is not null;

    /// <summary>The server (address and a fingerprint of its key): artwork cached from another server is never served for this one.</summary>
    public static async Task<string?> CacheScopeAsync(MediaServerApp app, HomepageWidgetContext context) =>
        (await app.ReadConnectionAsync(context.Services, context.Aborted)).ServerKey;

    private static async Task<MediaSource?> OpenAllowedAsync(MediaServerApp app, HomepageImageRequest request, HomepageWidgetContext context)
    {
        var settings = await app.ReadSettingsAsync(context.Services.GetRequiredService<SettingsStore>(), context.Aborted);
        if (!MediaServerClient.IsItemId(request.Image) || !MediaAccess.AllowsAny(app, settings, context.CallerGroupId))
        {
            return null;
        }

        var source = await MediaSource.OpenAsync(app, context.Services, context.Aborted);
        return await source.ShowsAsync(request.Image, context.Aborted) ? source : null;
    }
}
