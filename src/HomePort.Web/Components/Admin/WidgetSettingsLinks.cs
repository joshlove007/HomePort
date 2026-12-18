using HomePort.Web.Homepage;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// Ties homepage widgets to their settings pages through the pages' [AdminNav] registration: a page in
/// <see cref="AdminNav.HomepageGroup"/> is listed on the Homepage page instead of the menu, so a new widget page shows
/// up there by itself.
/// </summary>
internal static class WidgetSettingsLinks
{
    /// <summary>The widget's settings page and icon. No link when the page is one the caller may not open.</summary>
    public static (string? Href, string? Icon) For(HomepageWidgetInfo? widget, IReadOnlyList<AdminNavItem> visible)
    {
        if (widget?.Attribute.SettingsPage is not { } page)
        {
            return (null, null);
        }

        if (visible.FirstOrDefault(item => SamePath(item.Href, page)) is { } nav)
        {
            return (nav.Href, nav.Icon);
        }

        return AdminNav.Items.Any(item => SamePath(item.Href, page)) ? (null, null) : (page, null);
    }

    /// <summary>Widget settings pages (in the Homepage group) that no installed widget points at.</summary>
    public static IReadOnlyList<AdminNavItem> Unclaimed(IReadOnlyList<AdminNavItem> visible, IEnumerable<HomepageWidgetInfo> widgets)
    {
        var claimed = widgets.Select(widget => widget.Attribute.SettingsPage).OfType<string>().ToList();
        return [.. AdminNav.HomepageSettings(visible).Where(page => !claimed.Any(href => SamePath(href, page.Href)))];
    }

    public static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
