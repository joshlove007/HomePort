using System.Globalization;
using System.Text;
using MudBlazor;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// MudBlazor theme for the admin pages: the shared design tokens (docs/branding/tokens.md), the same colors as the
/// <c>--hp-*</c> tokens in wwwroot/app.css, so admin and portal look like one product (keep them in step).
/// </summary>
internal static class HomePortTheme
{
    // Plain names: MudBlazor quotes the ones with a space itself, so quotes here would end up inside the name.
    private static readonly string[] FontStack =
        ["Inter", "Segoe UI Variable Text", "Segoe UI", "system-ui", "-apple-system", "Roboto", "Helvetica Neue", "Arial", "sans-serif"];

    public static MudTheme Theme { get; } = new()
    {
        PaletteLight = new PaletteLight
        {
            // Links, text buttons and selected items: 6.7:1 on white, and still over 4.5:1 on its own 12% tint, where
            // --hp-blue (#2563eb) isn't. Filled buttons keep --hp-blue (app.css).
            Primary = "#1d4ed8",
            PrimaryContrastText = "#ffffff",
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
            // A field's outline needs 3:1 to be seen as a field (--hp-input-border).
            LinesInputs = "#7b8794",
            Divider = "#e2e8f0",
            TableLines = "#e2e8f0",
            // The status colors (--hp-ok, --hp-warn, --hp-error, --hp-info), their strong shade for small text on a tint
            // and white on a fill: 5:1 or more on each.
            Success = "#15803d",
            SuccessDarken = "#166534",
            SuccessContrastText = "#ffffff",
            Warning = "#b45309",
            WarningDarken = "#92400e",
            WarningContrastText = "#ffffff",
            Error = "#b91c1c",
            ErrorDarken = "#991b1b",
            ErrorContrastText = "#ffffff",
            Info = "#1d4ed8",
            InfoDarken = "#1e40af",
            InfoContrastText = "#ffffff",
        },
        PaletteDark = new PaletteDark
        {
            // A step lighter than the brand colors, which are below 4.5:1 on a dark surface, with navy text on a fill
            // (white on it would be 2.5:1).
            Primary = "#60a5fa",
            PrimaryContrastText = "#0f172a",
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
            LinesInputs = "#64748b",
            Divider = "#1e293b",
            TableLines = "#1e293b",
            // Light status colors on the dark surface, a lighter strong shade, and navy text on a fill.
            Success = "#4ade80",
            SuccessDarken = "#86efac",
            SuccessContrastText = "#0f172a",
            Warning = "#fbbf24",
            WarningDarken = "#fcd34d",
            WarningContrastText = "#0f172a",
            Error = "#fca5a5",
            ErrorDarken = "#fecaca",
            ErrorContrastText = "#0f172a",
            Info = "#93c5fd",
            InfoDarken = "#bfdbfe",
            InfoContrastText = "#0f172a",
        },
        LayoutProperties = new LayoutProperties
        {
            // Cards, menus and dialogs (--hp-radius); buttons and fields get 8px in app.css.
            DefaultBorderRadius = "12px",
            AppbarHeight = "64px",
            DrawerWidthLeft = "260px",
        },
        // Menus, lists and calendars go over the header (100 above MudBlazor's own): near the top of a small screen they open
        // upwards, and the header would cover their first lines. MudBlazor only sees to that for its own app bar.
        ZIndex = new ZIndex { Popover = 1310 },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = FontStack },
            H4 = new H4Typography { FontFamily = FontStack, FontWeight = "650", LetterSpacing = "-.02em" },
            // The page title, as on the portal's account pages: 1.5rem, 650, -.01em.
            H5 = new H5Typography { FontFamily = FontStack, FontWeight = "650", LetterSpacing = "-.01em", LineHeight = "1.25" },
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
        List<(string Name, object Value)> colors =
        [
            ("secondary", dark.Secondary),
            ("background", dark.Background), ("background-gray", dark.BackgroundGray), ("surface", dark.Surface),
            ("appbar-background", dark.AppbarBackground), ("appbar-text", dark.AppbarText),
            ("drawer-background", dark.DrawerBackground), ("drawer-text", dark.DrawerText), ("drawer-icon", dark.DrawerIcon),
            ("text-primary", dark.TextPrimary), ("text-secondary", dark.TextSecondary), ("text-disabled", dark.TextDisabled),
            ("action-default", dark.ActionDefault), ("action-default-hover", dark.ActionDefault.SetAlpha(dark.HoverOpacity).ToString(MudBlazor.Utilities.MudColorOutputFormats.RGBA)),
            ("action-disabled", dark.ActionDisabled),
            ("lines-default", dark.LinesDefault), ("lines-inputs", dark.LinesInputs), ("divider", dark.Divider),
            ("table-lines", dark.TableLines),
        ];

        // Primary and the status colors with their text-on-fill and strong shades, so a filled button or an alert in the
        // first paint already has the dark theme's pair.
        foreach (var (name, color, text, darken) in new[]
                 {
                     ("primary", dark.Primary, dark.PrimaryContrastText, dark.PrimaryDarken),
                     ("success", dark.Success, dark.SuccessContrastText, dark.SuccessDarken),
                     ("warning", dark.Warning, dark.WarningContrastText, dark.WarningDarken),
                     ("error", dark.Error, dark.ErrorContrastText, dark.ErrorDarken),
                     ("info", dark.Info, dark.InfoContrastText, dark.InfoDarken),
                 })
        {
            colors.Add((name, color));
            colors.Add(($"{name}-rgb", color.ToString(MudBlazor.Utilities.MudColorOutputFormats.ColorElements)));
            colors.Add(($"{name}-text", text));
            colors.Add(($"{name}-darken", darken));
        }

        var css = new StringBuilder("@media (prefers-color-scheme: dark) { :root { color-scheme: dark; ");
        foreach (var (name, value) in colors)
        {
            css.Append(CultureInfo.InvariantCulture, $"--mud-palette-{name}: {value}; ");
        }

        return css.Append("} }").ToString();
    }
}
