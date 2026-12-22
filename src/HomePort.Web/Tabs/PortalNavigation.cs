using HomePort.Data;

namespace HomePort.Web.Tabs;

/// <summary>
/// How people move between tabs, one or the other: the <c>sidebar</c> (no app launcher) or the <c>launcher</c> (no
/// sidebar, the content full width). The admin sets the default (<see cref="PortalSettings.NavigationStyle"/>);
/// each signed-in user may pick their own on the account page, stored in their own settings section.
/// </summary>
internal static class PortalNavigation
{
    public const string Sidebar = "sidebar";
    public const string Launcher = "launcher";

    /// <summary>The section holding one user's portal choices.</summary>
    public static string UserSection(int userId) => $"portal.user.{userId}";

    /// <summary><see cref="Sidebar"/>, <see cref="Launcher"/>, or null for anything else (empty means "use the default").</summary>
    public static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Sidebar => Sidebar,
        Launcher => Launcher,
        _ => null,
    };

    /// <summary>The user's own choice when they made one, else the site default, else the sidebar.</summary>
    public static string Resolve(string? siteDefault, string? userChoice) => Normalize(userChoice) ?? Normalize(siteDefault) ?? Sidebar;

    /// <summary>The style <paramref name="userId"/> sees (guests: null, the site default).</summary>
    public static async Task<string> ForAsync(SettingsStore settings, PortalSettings site, int? userId, CancellationToken cancellationToken) =>
        Resolve(site.NavigationStyle, userId is { } id ? (await settings.GetAsync<UserPortalSettings>(UserSection(id), cancellationToken)).NavigationStyle : null);
}

/// <summary>One user's portal choices, stored as <c>portal.user.&lt;id&gt;</c>.</summary>
internal sealed class UserPortalSettings
{
    /// <summary><c>sidebar</c>, <c>launcher</c>, or empty to follow the site default.</summary>
    public string NavigationStyle { get; set; } = string.Empty;

    /// <summary>Don't send what they type in Ctrl+K to docked apps (docs/dock/protocol.md §12.4).</summary>
    public bool NoAppSearch { get; set; }
}
