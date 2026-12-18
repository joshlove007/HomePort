using System.Text.Encodings.Web;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// Markup the sign-in layout (<see cref="SignInLayout"/>) and the single sign-on error page (Auth/Oidc/OidcErrors.cs)
/// share, so both look and behave the same: the light/dark switch and the brand above the card.
/// </summary>
internal static class SignInChrome
{
    /// <summary>The visitor's light/dark choice, shared with the portal: "light", "dark", or absent to follow the system.</summary>
    public const string ThemeCookie = "homeport_theme";

    public const string Tagline = "Every SHIP has a HomePort.";

    public static string? ThemeFrom(HttpRequest request) =>
        request.Cookies[ThemeCookie] is "light" or "dark" ? request.Cookies[ThemeCookie] : null;

    /// <summary>Three buttons, System / Light / Dark; signin.js writes the cookie (and deletes it for System).</summary>
    public static string ThemeSwitcher(string? theme) =>
        "<div class=\"hp-signin-theme\" role=\"group\" aria-label=\"Theme\">" +
        ThemeButton("system", "Match the system", MudBlazor.Icons.Material.Outlined.Computer, theme is null) +
        ThemeButton("light", "Light", MudBlazor.Icons.Material.Outlined.LightMode, theme == "light") +
        ThemeButton("dark", "Dark", MudBlazor.Icons.Material.Outlined.DarkMode, theme == "dark") +
        "</div>";

    public static string Brand(string logoUrl) =>
        $"<div class=\"hp-signin-brand\"><img src=\"{HtmlEncoder.Default.Encode(logoUrl)}\" alt=\"\" width=\"44\" height=\"44\" />" +
        $"<div><span class=\"hp-signin-brand-name\">HomePort</span><span class=\"hp-signin-tagline\">{Tagline}</span></div></div>";

    // MudBlazor's Material icons (Apache-2.0) are SVG markup without the outer <svg>.
    private static string ThemeButton(string value, string label, string icon, bool pressed) =>
        $"<button type=\"button\" data-hp-theme=\"{value}\" aria-pressed=\"{(pressed ? "true" : "false")}\" aria-label=\"{label}\" title=\"{label}\">" +
        $"<svg viewBox=\"0 0 24 24\" width=\"18\" height=\"18\" fill=\"currentColor\" aria-hidden=\"true\">{icon}</svg></button>";
}
