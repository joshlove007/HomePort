using System.Globalization;
using System.Text;
using MudBlazor;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// MudBlazor theme for the admin pages: the same colors as the <c>--hp-*</c> tokens in wwwroot/app.css, so admin and
/// portal look like one product (keep them in step): brand blue and teal, 12px corners.
/// </summary>
internal static class HomePortTheme
{
    private static readonly string[] FontStack =
        ["\"Inter\"", "\"Segoe UI Variable Text\"", "\"Segoe UI\"", "system-ui", "-apple-system", "Roboto", "\"Helvetica Neue\"", "Arial", "sans-serif"];

    public static MudTheme Theme { get; } = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#2563eb", // --hp-blue
            // The deeper teal of --hp-action-gradient: --hp-teal itself is below 4.5:1 as text on white.
            Secondary = "#0f766e",
            Tertiary = "#7c3aed",
            // The header is plain HTML (AdminLayout, admin.css); these only matter to a MudAppBar.
            AppbarBackground = "#ffffff",
            AppbarText = "#0f172a",
            Background = "#f6f8fb", // --hp-bg
            Surface = "#ffffff", // --hp-surface
            DrawerBackground = "#ffffff",
            DrawerText = "#0f172a",
            DrawerIcon = "#475569",
            TextPrimary = "#0f172a", // --hp-text
            TextSecondary = "#475569", // --hp-muted
            LinesDefault = "#e2e8f0", // --hp-border
            Divider = "#e2e8f0",
            TableLines = "#e2e8f0",
            // MudBlazor's amber is under 4.5:1 with white on it; dark text on it is over 8:1 (warning snackbars, filled
            // warning alerts and buttons).
            WarningContrastText = "#0f172a",
        },
        PaletteDark = new PaletteDark
        {
            // One step lighter than --hp-blue and --hp-teal: the brand colors themselves are below 4.5:1 on a dark surface.
            Primary = "#3b82f6",
            Secondary = "#2dd4bf",
            Tertiary = "#a78bfa",
            AppbarBackground = "#0f172a", // --hp-navy
            AppbarText = "#e2e8f0",
            Background = "#0b1220",
            Surface = "#111a2e",
            DrawerBackground = "#111a2e",
            DrawerText = "#e2e8f0",
            DrawerIcon = "#94a3b8",
            TextPrimary = "#e2e8f0",
            TextSecondary = "#94a3b8",
            LinesDefault = "#1e293b",
            Divider = "#1e293b",
            TableLines = "#1e293b",
            // As in the light theme: dark text on the amber.
            WarningContrastText = "#0f172a",
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "12px", // --hp-radius
            AppbarHeight = "64px",
            DrawerWidthLeft = "260px",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = FontStack },
            H4 = new H4Typography { FontFamily = FontStack, FontWeight = "650", LetterSpacing = "-.02em" },
            H5 = new H5Typography { FontFamily = FontStack, FontWeight = "600", LetterSpacing = "-.01em" },
            H6 = new H6Typography { FontFamily = FontStack, FontWeight = "600" },
            Button = new ButtonTypography { FontFamily = FontStack, FontWeight = "600", TextTransform = "none" },
        },
    };

    /// <summary>
    /// The dark colors under a <c>prefers-color-scheme: dark</c> media query. With no light/dark choice saved, the
    /// server can't know the system setting, so the first paint uses this until the live connection has asked.
    /// </summary>
    public static string SystemDarkCss { get; } = BuildSystemDarkCss(Theme.PaletteDark);

    private static string BuildSystemDarkCss(Palette dark)
    {
        (string Name, object Value)[] colors =
        [
            ("primary", dark.Primary), ("primary-rgb", dark.Primary.ToString(MudBlazor.Utilities.MudColorOutputFormats.ColorElements)), ("secondary", dark.Secondary),
            ("background", dark.Background), ("background-gray", dark.BackgroundGray), ("surface", dark.Surface),
            ("appbar-background", dark.AppbarBackground), ("appbar-text", dark.AppbarText),
            ("drawer-background", dark.DrawerBackground), ("drawer-text", dark.DrawerText), ("drawer-icon", dark.DrawerIcon),
            ("text-primary", dark.TextPrimary), ("text-secondary", dark.TextSecondary), ("text-disabled", dark.TextDisabled),
            ("action-default", dark.ActionDefault), ("action-default-hover", dark.ActionDefault.SetAlpha(dark.HoverOpacity).ToString(MudBlazor.Utilities.MudColorOutputFormats.RGBA)),
            ("action-disabled", dark.ActionDisabled),
            ("lines-default", dark.LinesDefault), ("lines-inputs", dark.LinesInputs), ("divider", dark.Divider),
            ("table-lines", dark.TableLines),
        ];

        var css = new StringBuilder("@media (prefers-color-scheme: dark) { :root { color-scheme: dark; ");
        foreach (var (name, value) in colors)
        {
            css.Append(CultureInfo.InvariantCulture, $"--mud-palette-{name}: {value}; ");
        }

        return css.Append("} }").ToString();
    }
}
