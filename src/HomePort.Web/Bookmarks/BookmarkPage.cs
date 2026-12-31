using HomePort.Data;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Bookmarks;

/// <summary>A bookmark as people see it. <see cref="Url"/> is null when the stored address isn't http(s): shown, not a link.</summary>
public sealed record BookmarkLink(string Name, string? Url, TabIcon Icon, BookmarkColors Colors);

/// <summary>A bookmark category with the bookmarks the caller may see, in order.</summary>
public sealed record BookmarkSection(string Name, IReadOnlyList<BookmarkLink> Bookmarks);

/// <summary>
/// What the Bookmarks tab, the homepage widget and <c>GET /api/v2/plugins/bookmark/page</c> show: categories by order,
/// each with its enabled bookmarks the caller's group may see (group id at most the bookmark's), by order. Categories
/// with nothing to show are left out, and so are bookmarks whose category no longer exists.
/// </summary>
internal static class BookmarkPage
{
    public static async Task<IReadOnlyList<BookmarkSection>> LoadAsync(HomePortDb db, int callerGroupId, CancellationToken cancellationToken)
    {
        var categories = await db.BookmarkCategories.AsNoTracking().ToListAsync(cancellationToken);
        var bookmarks = await db.Bookmarks.AsNoTracking()
            .Where(b => b.Enabled && callerGroupId <= b.GroupId)
            .ToListAsync(cancellationToken);
        var docks = await Dock.DockApps.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        return [.. Arrange(categories, bookmarks).Select(section => section with
        {
            Bookmarks = [.. section.Bookmarks.Select(bookmark => bookmark with { Url = docks.Outside(bookmark.Url) })],
        })];
    }

    /// <summary>Sorts and groups <paramref name="visible"/> (bookmarks already filtered for the caller) by category.</summary>
    internal static List<BookmarkSection> Arrange(IEnumerable<BookmarkCategory> categories, IReadOnlyList<Bookmark> visible) =>
        [.. categories
            .OrderBy(category => category.Order).ThenBy(category => category.Id)
            .Select(category => new BookmarkSection(
                category.Name,
                [.. visible.Where(b => b.CategoryId == category.CategoryId).OrderBy(b => b.Order).ThenBy(b => b.Id).Select(ToLink)]))
            .Where(section => section.Bookmarks.Count > 0)];

    private static BookmarkLink ToLink(Bookmark bookmark) => new(
        bookmark.Name,
        BookmarkRules.IsWebUrl(bookmark.Url) ? bookmark.Url.Trim() : null,
        BookmarkRules.ResolveIcon(bookmark.Image),
        BookmarkColors.From(bookmark.BackgroundColor, bookmark.TextColor));
}
