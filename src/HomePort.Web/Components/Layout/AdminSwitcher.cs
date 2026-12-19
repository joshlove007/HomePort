using HomePort.Web.Components.Portal;
using HomePort.Web.Tabs;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// The quick switcher on the admin pages. Its list (the caller's tabs and the admin pages they may open) is static
/// markup App.razor renders after the live admin page, so it never rides along in the state carried over to the live
/// connection and the interactive page never re-renders it under js/palette.js. AdminLayout asks the same question to
/// decide on the header's Search pill.
/// </summary>
internal static class AdminSwitcher
{
    private static readonly object CacheKey = new();

    /// <summary>The entries for a signed-in caller on an admin page; empty otherwise.</summary>
    public static async Task<IReadOnlyList<QuickSwitcherEntry>> ForRequestAsync(HttpContext http) =>
        http.User.Identity?.IsAuthenticated == true ? Entries(http, await PortalMenu.GetAsync(http)) : [];

    public static IReadOnlyList<QuickSwitcherEntry> Entries(HttpContext http, PortalMenu menu)
    {
        if (http.Items[CacheKey] is IReadOnlyList<QuickSwitcherEntry> cached)
        {
            return cached;
        }

        var entries = QuickSwitcherEntries.For(menu);
        http.Items[CacheKey] = entries;
        return entries;
    }
}
