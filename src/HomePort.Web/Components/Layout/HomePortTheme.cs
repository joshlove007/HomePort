using MudBlazor;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// MudBlazor theme for the admin pages. Same palette as SHIP and as the CSS variables in wwwroot/app.css (keep them
/// in step): blue #2563eb to teal #0d9488, navy app bar.
/// </summary>
internal static class HomePortTheme
{
    private static readonly string[] FontStack =
        ["\"Inter\"", "\"Segoe UI Variable Text\"", "\"Segoe UI\"", "system-ui", "-apple-system", "Roboto", "\"Helvetica Neue\"", "Arial", "sans-serif"];

    private static readonly string[] HeadingFontStack = ["\"Sora\"", .. FontStack];

    public static MudTheme Theme { get; } = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#2563eb",
            Secondary = "#0d9488",
            Tertiary = "#7c3aed",
            AppbarBackground = "#0f172a",
            AppbarText = "#f8fafc",
            Background = "#f6f8fb",
            Surface = "#ffffff",
            DrawerBackground = "#ffffff",
            TextPrimary = "#0f172a",
            TextSecondary = "#475569",
            LinesDefault = "#e2e8f0",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#60a5fa",
            Secondary = "#2dd4bf",
            Tertiary = "#a78bfa",
            AppbarBackground = "#0b1220",
            AppbarText = "#e2e8f0",
            Background = "#0b1220",
            Surface = "#111a2e",
            DrawerBackground = "#0f172a",
            TextPrimary = "#e2e8f0",
            TextSecondary = "#94a3b8",
            LinesDefault = "#1e293b",
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "12px",
            AppbarHeight = "64px",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = FontStack },
            H4 = new H4Typography { FontFamily = HeadingFontStack, FontWeight = "650", LetterSpacing = "-.02em" },
            H5 = new H5Typography { FontFamily = HeadingFontStack, FontWeight = "600", LetterSpacing = "-.01em" },
            H6 = new H6Typography { FontFamily = HeadingFontStack, FontWeight = "600" },
            Button = new ButtonTypography { FontFamily = FontStack, FontWeight = "600", TextTransform = "none" },
        },
    };
}
