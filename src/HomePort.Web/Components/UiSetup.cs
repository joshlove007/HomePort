using Microsoft.AspNetCore.ResponseCompression;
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
        // Asks before an editor dialog throws away edits.
        builder.Services.AddScoped<MudBlazor.IDialogService, Admin.UnsavedDialogs>();
        // Outlined, dense inputs on every admin form (see MudInputDefaults).
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.IComponentActivator, MudInputDefaults>();
        builder.Services.AddScoped<Admin.AdminChanges>();
        builder.Services.AddResponseCompression(options =>
        {
            // Only package files (see MapHomePortUi): static CSS and scripts, never a page or anything with a secret in it.
            options.EnableForHttps = true;
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = System.IO.Compression.CompressionLevel.Optimal);
    }

    public static void MapHomePortUi(this WebApplication app)
    {
        // The build compresses HomePort's own files ahead of time, but a package's fingerprinted file (MudBlazor.min.css,
        // 640 KB, the one the pages link) has no compressed copy. Compressed on the fly instead: browsers keep it a year.
        app.UseWhen(http => http.Request.Path.StartsWithSegments("/_content", StringComparison.OrdinalIgnoreCase),
            content => content.UseResponseCompression());
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null);
    }
}
