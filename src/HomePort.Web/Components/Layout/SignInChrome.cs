using System.Text.Encodings.Web;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// Markup the sign-in layout (<see cref="SignInLayout"/>) and the single sign-on error page (Auth/Oidc/OidcErrors.cs)
/// share, so both look and behave the same: the brand above the card and the light/dark row under it.
/// </summary>
internal static class SignInChrome
{
    /// <summary>The visitor's light/dark choice, shared with the portal: "light", "dark", or absent to follow the system.</summary>
    public const string ThemeCookie = "homeport_theme";

    public const string Tagline = "Every SHIP has a HomePort.";

    public static string? ThemeFrom(HttpRequest request) =>
        request.Cookies[ThemeCookie] is "light" or "dark" ? request.Cookies[ThemeCookie] : null;

    /// <summary>
    /// "Light · Dark · Auto", a small row of text buttons under the card, so the page stays the brand and one box with
    /// one primary action; signin.js writes the cookie (and deletes it for Auto, which follows the system).
    /// </summary>
    public static string ThemeSwitcher(string? theme) =>
        "<div class=\"hp-signin-theme\" role=\"group\" aria-label=\"Theme\">" +
        ThemeButton("light", "Light", "Light", theme == "light") + Dot +
        ThemeButton("dark", "Dark", "Dark", theme == "dark") + Dot +
        ThemeButton("system", "Auto", "Match the system", theme is null) +
        "</div>";

    public static string Brand(string logoUrl) =>
        $"<div class=\"hp-signin-brand\"><img src=\"{HtmlEncoder.Default.Encode(logoUrl)}\" alt=\"\" width=\"44\" height=\"44\" />" +
        $"<div><span class=\"hp-signin-brand-name\">HomePort</span><span class=\"hp-signin-tagline\">{Tagline}</span></div></div>";

    private const string Dot = "<span aria-hidden=\"true\">·</span>";

    private static string ThemeButton(string value, string text, string title, bool pressed) =>
        $"<button type=\"button\" data-hp-theme=\"{value}\" aria-pressed=\"{(pressed ? "true" : "false")}\" title=\"{title}\">{text}</button>";
}
