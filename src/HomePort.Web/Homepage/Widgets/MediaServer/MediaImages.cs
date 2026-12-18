using HomePort.Integrations.MediaServer;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// Artwork for <c>/api/v2/homepage/image?source=jellyfin|emby</c>: <c>img</c> is an item id, the caller must be allowed
/// a block, and the library account must see the item (<see cref="MediaLibraryAccess"/>). Anything else is refused,
/// which is final. The API key is added here, on the server; the image comes only from the configured server. One image
/// request reads the settings and the connection once (<see cref="SnapshotAsync"/>), so the cache scope, the visibility
/// check and the fetch are all for the same server even when an admin saves another one meanwhile.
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
        (await SnapshotAsync(app, context)).Connection.ServerKey;

    private static async Task<MediaSource?> OpenAllowedAsync(MediaServerApp app, HomepageImageRequest request, HomepageWidgetContext context)
    {
        var snapshot = await SnapshotAsync(app, context);
        if (!MediaServerClient.IsItemId(request.Image) || !MediaAccess.AllowsAny(app, snapshot.Settings, context.CallerGroupId))
        {
            return null;
        }

        var source = MediaSource.Open(app, context.Services, snapshot);
        return await source.ShowsAsync(request.Image, context.Aborted) ? source : null;
    }

    /// <summary>The settings and the connection this image request uses, read once (in one snapshot) and kept for the request.</summary>
    private static async Task<MediaSaved> SnapshotAsync(MediaServerApp app, HomepageWidgetContext context)
    {
        var key = $"HomePort.MediaImages.{app.Type}";
        if (context.Http.Items.TryGetValue(key, out var kept) && kept is MediaSaved snapshot)
        {
            return snapshot;
        }

        snapshot = await app.ReadAsync(context.Services, context.Aborted);
        context.Http.Items[key] = snapshot;
        return snapshot;
    }
}
