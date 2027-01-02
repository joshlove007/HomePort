using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Tabs;

namespace HomePort.Web.Components.Portal;

/// <summary>
/// The admin pages' settings in the quick switcher (Ctrl+K), for Co-Admins and up: every card and field on the pages their
/// group can open (<see cref="AdminSettings"/>), by name. js/palette.js asks once, when somebody first types, and looks
/// through them itself. Never what's set, or whether it is.
/// </summary>
internal static class SettingsSearch
{
    public const string Path = "/api/admin/settings/names";

    /// <param name="Name">The page's name, with the one it sits under when two have the same.</param>
    internal sealed record Page(string Name, string Href, IReadOnlyList<Entry> Settings);

    /// <param name="Words">More words it's found by.</param>
    internal sealed record Entry(string Card, string Label, string? Words);

    public static void Map(IEndpointRouteBuilder app) => app.MapGet(Path, NamesAsync).RequireGroup(GroupLevels.CoAdmin);

    private static async Task<IResult> NamesAsync(HttpContext http, HomePortDb db, SettingsStore settings, TimeProvider time, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        // Their rights now, not those the page was opened with.
        return await AdminPage.ResolveCallerAsync(db, CurrentUser.From(http), time.GetUtcNow().UtcDateTime, cancellationToken) is { } caller
            ? Results.Ok(new { pages = For(caller, await PortalMode.IsFrontDoorAsync(settings, cancellationToken)) })
            : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    internal static IReadOnlyList<Page> For(CurrentUser caller, bool frontDoor)
    {
        var visible = QuickSwitcherEntries.AdminPages(caller, frontDoor);
        var pages = visible.Where(item => !item.IsSection).ToList();
        var twice = pages.GroupBy(page => page.Title, StringComparer.OrdinalIgnoreCase).Where(same => same.Count() > 1).Select(same => same.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The switcher's own rows have these already.
        var listed = visible.Where(item => item.IsSection).Select(item => (item.Parent, item.Title)).ToHashSet();
        return
        [
            .. AdminSettings.All
                .Where(setting => (!setting.AdminsOnly || caller.Meets(GroupLevels.Admin)) && (setting.Label.Length > 0 || !listed.Contains((setting.Route, setting.Card))))
                .GroupBy(setting => setting.Route, StringComparer.Ordinal)
                .Join(pages, group => group.Key, page => page.Href, (group, page) => new Page(
                    twice.Contains(page.Title) && pages.Find(parent => parent.Href == page.Parent) is { } parent ? $"{parent.Title} › {page.Title}" : page.Title,
                    page.Href, [.. group.Select(setting => new Entry(setting.Card, setting.Label, setting.Words))]), StringComparer.Ordinal),
        ];
    }
}
