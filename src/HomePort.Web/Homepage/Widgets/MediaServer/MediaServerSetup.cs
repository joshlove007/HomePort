using HomePort.Integrations;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>Services of the Jellyfin and Emby widgets: each app's HTTP clients and the shared library access cache.</summary>
internal static class MediaServerSetup
{
    public static void AddServices(WebApplicationBuilder builder, MediaServerApp app)
    {
        builder.Services.AddIntegrationClient(app.Type);
        builder.Services.TryAddSingleton<MediaLibraryAccess>();
    }
}
