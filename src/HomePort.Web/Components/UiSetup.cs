using MudBlazor.Services;

namespace HomePort.Web.Components;

/// <summary>
/// The Blazor UI. Pages are static server-rendered HTML unless they say <c>@rendermode InteractiveServer</c>
/// (the admin pages), in which case <see cref="App"/> makes the whole page, layout included, interactive.
/// </summary>
internal static class UiSetup
{
    /// <summary>The largest message a browser may send over the live connection; a bigger one drops the circuit.</summary>
    public const int MaxReceiveMessageBytes = 512 * 1024;

    public static void AddHomePortUi(this WebApplicationBuilder builder)
    {
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents()
            // The live connection starts with the state carried over from prerendering (the header, an Overview),
            // which grows with real data (avatars, many tabs, audit lines). 32 KB, the default, was too small.
            .AddHubOptions(options => options.MaximumReceiveMessageSize = MaxReceiveMessageBytes);
        // HomePort sets CSP and X-Frame-Options itself (see SecurityHeaders) so framing can be allowed for configured origins.
        builder.Services.AddAntiforgery(options => options.SuppressXFrameOptionsHeader = true);
        builder.Services.AddMudServices(mud =>
        {
            // One place for every message: bottom centre (never over the header), short, gone after 4 seconds.
            mud.SnackbarConfiguration.PositionClass = MudBlazor.Defaults.Classes.Position.BottomCenter;
            mud.SnackbarConfiguration.VisibleStateDuration = 4000;
            mud.SnackbarConfiguration.ShowTransitionDuration = 150;
            mud.SnackbarConfiguration.HideTransitionDuration = 150;
            mud.SnackbarConfiguration.NewestOnTop = false;
            mud.SnackbarConfiguration.PreventDuplicates = true;
            mud.SnackbarConfiguration.MaxDisplayedSnackbars = 3;
            mud.SnackbarConfiguration.ShowCloseIcon = true;
        });
        // Outlined, dense inputs on every admin form (see MudInputDefaults).
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.IComponentActivator, MudInputDefaults>();
        builder.Services.AddScoped<Admin.AdminChanges>();
    }

    public static void MapHomePortUi(this WebApplication app)
    {
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null);
    }
}
