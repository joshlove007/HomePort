using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Tabs;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// What <see cref="HomePortHeader"/> shows. The portal builds it with <see cref="ForPortalAsync"/>; another layout (the
/// admin pages) can build one the same way while it still has the request, or fill in only what it needs.
/// </summary>
public sealed record HeaderModel
{
    public bool SignedIn { get; init; }

    /// <summary>The account menu's name; empty for guests.</summary>
    public string DisplayName { get; init; } = string.Empty;

    public string? Avatar { get; init; }

    /// <summary>Co-Admin and Admin: the gear button and the menu's Admin link.</summary>
    public bool ShowAdmin { get; init; }

    /// <summary>The gear button itself; the admin pages leave it out, since their menu already leads to the Overview.</summary>
    public bool ShowAdminButton { get; init; } = true;

    public bool ShowSpeedtest { get; init; }

    /// <summary>The Chat plugin's page, for people who may use it.</summary>
    public bool ShowChat { get; init; }

    /// <summary>The 9-dot button and its tiles; no button when empty.</summary>
    public IReadOnlyList<LauncherGroup> Launcher { get; init; } = [];

    /// <summary>
    /// Show the 9-dot launcher: the portal's launcher navigation style only (the sidebar style has the sidebar instead,
    /// never both), and never on the admin pages.
    /// </summary>
    public bool ShowLauncher { get; init; }

    /// <summary>
    /// The menu (hamburger) button for the sidebar (element id <c>hp-sidebar</c>): it hides and shows the sidebar on wide
    /// screens and slides it in on narrow ones.
    /// </summary>
    public bool ShowMenuButton { get; init; }

    /// <summary>The open tab's name, shown next to the logo on narrow screens (portal.js keeps it current).</summary>
    public string? Title { get; init; }

    /// <summary>The open tab's logo, shown with <see cref="Title"/> on wide screens.</summary>
    public TabIcon? TitleIcon { get; init; }

    /// <summary>A word after the brand name, such as "Admin".</summary>
    public string? Tag { get; init; }

    /// <summary>The "Search" pill (wide screens) that opens the quick switcher, <c>#hp-palette</c>, which the page renders.</summary>
    public bool ShowSearch { get; init; }

    /// <summary>The translated header controls; carried into interactive admin rendering.</summary>
    public string UiLanguage { get; init; } = "en";

    /// <summary>
    /// Reload and open-in-a-new-window buttons for the open iframe tab. Rendered when true, shown while
    /// <see cref="FrameUrl"/> is set; portal.js keeps them current as tabs change (<c>hp:tabshown</c>).
    /// </summary>
    public bool ShowTabActions { get; init; }

    /// <summary>The open tab's address when it's an iframe tab.</summary>
    public string? FrameUrl { get; init; }

    /// <summary>Guests get a "Sign in" button, except on the sign-in page itself.</summary>
    public bool ShowSignIn { get; init; }

    /// <summary><c>system</c>, <c>light</c> or <c>dark</c>: the <c>homeport_theme</c> cookie, absent meaning system.</summary>
    public string Theme { get; init; } = HeaderTheme.System;

    internal static async Task<HeaderModel> ForPortalAsync(HttpContext http, PortalMenu menu, bool failed)
    {
        var path = http.Request.Path;
        var onShell = (path == "/" && !menu.FrontDoor) || path.StartsWithSegments("/tab", StringComparison.OrdinalIgnoreCase);
        var current = path == "/" ? (menu.FrontDoor ? null : menu.DefaultTab)
            : onShell ? menu.Find(http.GetRouteValue("Name") as string)
            : null;
        return new HeaderModel
        {
            SignedIn = menu.Caller.IsSignedIn,
            DisplayName = menu.DisplayName,
            Avatar = menu.Avatar,
            ShowAdmin = menu.Caller.Meets(GroupLevels.CoAdmin),
            ShowSpeedtest = !failed && menu.Caller.IsSignedIn && await SpeedtestAccess.CheckAsync(http) == SpeedtestAccessResult.Allowed,
            ShowChat = !failed && menu.Caller.IsSignedIn && await ChatAccess.CheckAsync(http) == ChatAccessResult.Allowed,
            Launcher = menu.LauncherGroups,
            ShowLauncher = !menu.UsesSidebar,
            ShowMenuButton = menu.UsesSidebar && menu.Tabs.Count > 0,
            Title = current is { OpensInPortal: true } ? current.Name : null,
            TitleIcon = current is { OpensInPortal: true } ? current.Icon : null,
            ShowTabActions = onShell && menu.PortalTabs.Any(tab => tab.Kind == TabKind.Iframe),
            FrameUrl = current is not { Kind: TabKind.Iframe } ? null : menu.DockFor(current) is null ? current.Url : Dock.DockRules.Standalone(current.Url!),
            ShowSignIn = !path.Equals(AuthSetup.SignInPath, StringComparison.OrdinalIgnoreCase),
            Theme = HeaderTheme.From(http),
            UiLanguage = UiText.For(http.Request).Language,
        };
    }
}

/// <summary>The shared light/dark choice: the <c>homeport_theme</c> cookie, written by js/header.js.</summary>
public static class HeaderTheme
{
    public const string Cookie = "homeport_theme";
    public const string System = "system";
    public const string Light = "light";
    public const string Dark = "dark";

    /// <summary>Browser chrome colours (<c>theme-color</c>): the header's background in each mode.</summary>
    public const string LightColor = "#ffffff";
    public const string DarkColor = "#0b1220";

    public static string From(HttpContext http) => http.Request.Cookies[Cookie] is Light or Dark ? http.Request.Cookies[Cookie]! : System;
}
