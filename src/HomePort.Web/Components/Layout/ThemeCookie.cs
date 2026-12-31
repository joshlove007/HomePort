using OwnWaters.UI.Theme;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// Where HomePort keeps the light/dark choice (<see cref="ThemeChoice"/>, from the shared library): one cookie for the
/// portal, the sign-in pages, the admin pages and every app's bar, written by js/header.js and the sign-in pages' script.
/// </summary>
internal static class ThemeCookie
{
    public const string Name = "homeport_theme";

    public static string From(HttpContext http) => ThemeChoice.From(http.Request, Name);

    /// <summary>"light" or "dark" for a <c>data-theme</c> attribute, or null to follow the system.</summary>
    public static string? Chosen(HttpRequest request) => ThemeChoice.From(request, Name) is not ThemeChoice.System and var choice ? choice : null;
}
