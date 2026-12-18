using MudBlazor.Services;

namespace HomePort.Web.Components;

/// <summary>
/// The Blazor UI. Pages are static server-rendered HTML unless they say <c>@rendermode InteractiveServer</c>
/// (the admin pages), in which case <see cref="App"/> makes the whole page, layout included, interactive.
/// </summary>
internal static class UiSetup
{
    public static void AddHomePortUi(this WebApplicationBuilder builder)
    {
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();
        // HomePort sets CSP and X-Frame-Options itself (see SecurityHeaders) so framing can be allowed for configured origins.
        builder.Services.AddAntiforgery(options => options.SuppressXFrameOptionsHeader = true);
        builder.Services.AddMudServices();
        builder.Services.AddScoped<Admin.AdminChanges>();
    }

    public static void MapHomePortUi(this WebApplication app)
    {
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null);
    }
}
