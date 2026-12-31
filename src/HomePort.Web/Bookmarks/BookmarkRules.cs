using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Bookmarks;

/// <summary>
/// Defaults, validation and the multi-row changes for bookmarks and bookmark categories, shared by the admin page and
/// the compat routes (docs/spec/api/plugins.md, "Bookmarks plugin"). Callers run them inside <see cref="AdminWrite"/>.
/// </summary>
internal static partial class BookmarkRules
{
    public const int NameLimit = 50;

    public const int UrlLimit = 2000;

    public const int ImageLimit = 1000;

    public const int HeaderLimit = 100;

    public const string UnsortedName = "Unsorted";

    /// <summary>The page a Bookmarks tab points at; the importer maps Organizr's <c>api/v2/plugins/bookmark/page</c> to it.</summary>
    public const string PagePath = "/bookmarks";

    public const string TabName = "Bookmarks";

    public const string TabImage = "fontawesome::book";

    /// <summary>An http(s) address with a valid host name: the only kind of bookmark people can open.</summary>
    public static bool IsWebUrl(string? url)
    {
        url = url?.Trim();
        return !string.IsNullOrEmpty(url) &&
               !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
               Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               uri.HasValidHost();
    }

    /// <summary>
    /// What a bookmark's icon reference shows (see <see cref="TabIcons.Resolve"/>), with one more check: an http(s)
    /// image address must be a whole one (<see cref="IsWebUrl"/>), or the generic icon is shown instead.
    /// </summary>
    public static TabIcon ResolveIcon(string? reference)
    {
        var icon = TabIcons.Resolve(reference);
        return icon.Url is { } url &&
               (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
               !IsWebUrl(url)
            ? TabIcon.Fallback
            : icon;
    }

    /// <summary>
    /// An icon HomePort can show (an http(s) image, an upload, a dashboard-icons name, see <see cref="ResolveIcon"/>) or
    /// an icon-set reference such as Organizr's <c>fontawesome::book</c>, which shows the generic icon.
    /// </summary>
    public static bool IsIconReference(string? reference)
    {
        reference = reference?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > ImageLimit || reference.Any(char.IsControl))
        {
            return false;
        }

        try
        {
            return !ReferenceEquals(ResolveIcon(reference), TabIcon.Fallback) || IconSetReference().IsMatch(reference);
        }
        catch (ArgumentException)
        {
            // Whatever the path helpers can't take isn't an icon.
            return false;
        }
    }

    // ---- Bookmarks ---------------------------------------------------------------------------------------------

    /// <summary>A bookmark with the defaults a new one gets: default group and bookmark category, disabled, last in order.</summary>
    public static async Task<Bookmark> NewAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var groupId = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var categoryId = await db.BookmarkCategories.Where(c => c.IsDefault).Select(c => (int?)c.CategoryId).FirstOrDefaultAsync(cancellationToken) ?? 0;
        var order = await db.Bookmarks.MaxAsync(b => (int?)b.Order, cancellationToken) ?? 0;
        return new Bookmark { Name = string.Empty, Url = string.Empty, GroupId = groupId, CategoryId = categoryId, Enabled = false, Order = order + 1 };
    }

    /// <summary>What an error calls each field of a bookmark.</summary>
    internal sealed record Words(string Name, string Url, string Image, string BackgroundColor, string TextColor)
    {
        /// <summary>Organizr's, for the compat routes: it keeps bookmarks as a kind of tab.</summary>
        public static readonly Words Organizr = new("Tab name", "Tab url", "Tab image", "Tab background color", "Tab text color");

        /// <summary>As the admin page labels them.</summary>
        public static readonly Words Page = new("Name", "Address", "Icon", "Background colour", "Text colour");
    }

    /// <summary>A bookmark someone else deleted meanwhile, for the admin page.</summary>
    internal static readonly AdminError Gone = new(StatusCodes.Status404NotFound, "This bookmark isn't there any more. Reload the page.");

    /// <summary>Every rule a complete bookmark must pass, in the order the compat routes check them.</summary>
    public static async Task<AdminError?> ValidateAsync(HomePortDb db, Bookmark bookmark, Words words, CancellationToken cancellationToken) =>
        await CheckNameAsync(db, bookmark.Name, bookmark.Id, words, cancellationToken)
        ?? CheckUrl(bookmark.Url, words)
        ?? CheckImage(bookmark.Image, words)
        ?? CheckColor(bookmark.BackgroundColor, words.BackgroundColor)
        ?? CheckColor(bookmark.TextColor, words.TextColor)
        ?? CheckGroup(bookmark.GroupId);

    /// <summary>Required, at most 50 characters, unique ignoring case. <paramref name="bookmarkId"/> is the one being edited (0 for a new one).</summary>
    public static async Task<AdminError?> CheckNameAsync(HomePortDb db, string? name, int bookmarkId, Words words, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return AdminError.NotSupplied(words.Name);
        }

        if (name.Length > NameLimit)
        {
            return AdminError.OverLimit(NameLimit);
        }

        // NOCASE compares like the other name columns: ASCII letters without case.
        return await db.Bookmarks.AnyAsync(b => EF.Functions.Collate(b.Name, "NOCASE") == name && b.Id != bookmarkId, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, $"{words.Name}: {name} is already taken")
            : null;
    }

    public static AdminError? CheckUrl(string? url, Words words) =>
        string.IsNullOrWhiteSpace(url) ? AdminError.NotSupplied(words.Url)
        : url.Length > UrlLimit ? AdminError.OverLimit(UrlLimit)
        : IsWebUrl(url) ? null
        : new AdminError(StatusCodes.Status422UnprocessableEntity, $"{words.Url} must be an http or https address");

    public static AdminError? CheckImage(string? image, Words words) =>
        string.IsNullOrWhiteSpace(image) ? AdminError.NotSupplied(words.Image)
        : image.Length > ImageLimit ? AdminError.OverLimit(ImageLimit)
        : IsIconReference(image) ? null
        : AdminError.Invalid(words.Image);

    /// <param name="what">The field's name in <see cref="Words"/>.</param>
    public static AdminError? CheckColor(string? color, string what) =>
        string.IsNullOrWhiteSpace(color) ? AdminError.NotSupplied(what)
        : BookmarkColors.IsHexColor(color) ? null
        : AdminError.Invalid(what);

    public static AdminError? CheckGroup(int groupId) =>
        groupId is < 0 or > GroupLevels.Max ? AdminError.Invalid("group_id") : null;

    /// <summary>
    /// A bookmark dropped on the admin page, in the page's own list: moved to <paramref name="index"/> among the
    /// bookmarks of <paramref name="categoryId"/>, so a second drop builds on it before the first is saved. Found by id,
    /// since a reload during the drag makes new rows. Returns that category's new order, or null when it's gone.
    /// </summary>
    public static List<int>? MoveInList(List<Bookmark> bookmarks, int bookmarkId, int categoryId, int index)
    {
        if (bookmarks.Find(b => b.Id == bookmarkId) is not { } moved)
        {
            return null;
        }

        bookmarks.Remove(moved);
        moved.CategoryId = categoryId;
        var others = bookmarks.Where(b => b.CategoryId == categoryId).ToList();
        index = Math.Clamp(index, 0, others.Count);
        bookmarks.Insert(index == others.Count ? bookmarks.Count : bookmarks.IndexOf(others[index]), moved);
        return [.. bookmarks.Where(b => b.CategoryId == categoryId).Select(b => b.Id)];
    }

    /// <summary>The same for a dropped bookmark category. Returns the new order of all of them, or null when it's gone.</summary>
    public static List<int>? MoveInList(List<BookmarkCategory> categories, int categoryRowId, int index)
    {
        if (categories.Find(c => c.Id == categoryRowId) is not { } moved)
        {
            return null;
        }

        categories.Remove(moved);
        categories.Insert(Math.Clamp(index, 0, categories.Count), moved);
        return [.. categories.Select(c => c.Id)];
    }

    /// <summary>
    /// Puts <paramref name="bookmarkId"/> in bookmark category <paramref name="categoryId"/> and numbers the bookmarks
    /// of that category 1, 2, 3... in the order given (drag and drop on the admin page).
    /// </summary>
    public static async Task<AdminError?> MoveAsync(HomePortDb db, int bookmarkId, int categoryId, IReadOnlyList<int> orderInCategory, CancellationToken cancellationToken)
    {
        var moved = await db.Bookmarks.FirstOrDefaultAsync(b => b.Id == bookmarkId, cancellationToken);
        if (moved is null)
        {
            return Gone;
        }

        moved.CategoryId = categoryId;
        var bookmarks = await db.Bookmarks.Where(b => orderInCategory.Contains(b.Id)).ToDictionaryAsync(b => b.Id, cancellationToken);
        for (var i = 0; i < orderInCategory.Count; i++)
        {
            if (bookmarks.TryGetValue(orderInCategory[i], out var bookmark))
            {
                bookmark.Order = i + 1;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The compat reorder: sets each listed bookmark's order as given.</summary>
    public static async Task SetBookmarkOrdersAsync(HomePortDb db, IReadOnlyList<(int Id, int Order)> items, CancellationToken cancellationToken)
    {
        foreach (var (id, position) in items)
        {
            await db.Bookmarks.Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Order, position), cancellationToken);
        }
    }

    // ---- Categories --------------------------------------------------------------------------------------------

    /// <summary>
    /// A category last in order with the next free key. Keys bookmarks still point at count as used, so a new category
    /// never adopts the orphaned bookmarks of a deleted one.
    /// </summary>
    public static async Task<BookmarkCategory> NewCategoryAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var order = await db.BookmarkCategories.MaxAsync(c => (int?)c.Order, cancellationToken) ?? 0;
        var categoryKey = await db.BookmarkCategories.MaxAsync(c => (int?)c.CategoryId, cancellationToken) ?? 0;
        var bookmarkKey = await db.Bookmarks.MaxAsync(b => (int?)b.CategoryId, cancellationToken) ?? 0;
        return new BookmarkCategory { Name = string.Empty, Order = order + 1, CategoryId = Math.Max(categoryKey, bookmarkKey) + 1 };
    }

    public static async Task<AdminError?> CheckCategoryNameAsync(HomePortDb db, string? name, int categoryRowId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return AdminError.NotSupplied("Category name");
        }

        if (name.Length > NameLimit)
        {
            return AdminError.OverLimit(NameLimit);
        }

        // The column is NOCASE, so this compares without regard to case.
        return await db.BookmarkCategories.AnyAsync(c => c.Name == name && c.Id != categoryRowId, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, $"Category name: {name} is already taken")
            : null;
    }

    /// <summary>
    /// Keeps exactly one default category: when <paramref name="category"/> is the default the others lose it, and
    /// when none is left (after a delete, say) the one with the lowest key becomes it. Saves.
    /// </summary>
    public static async Task KeepOneDefaultAsync(HomePortDb db, BookmarkCategory? category, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        if (category is { IsDefault: true })
        {
            await db.BookmarkCategories.Where(c => c.Id != category.Id && c.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDefault, false), cancellationToken);
        }

        if (!await db.BookmarkCategories.AnyAsync(c => c.IsDefault, cancellationToken) &&
            await db.BookmarkCategories.OrderBy(c => c.CategoryId).Select(c => (int?)c.Id).FirstOrDefaultAsync(cancellationToken) is { } first)
        {
            await db.BookmarkCategories.Where(c => c.Id == first).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDefault, true), cancellationToken);
        }
    }

    /// <summary>Gives the categories (by row id) orders 1, 2, 3... in the sequence given.</summary>
    public static async Task ReorderCategoriesAsync(HomePortDb db, IReadOnlyList<int> rowIds, CancellationToken cancellationToken)
    {
        var categories = await db.BookmarkCategories.Where(c => rowIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        for (var i = 0; i < rowIds.Count; i++)
        {
            if (categories.TryGetValue(rowIds[i], out var category))
            {
                category.Order = i + 1;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The compat reorder: sets each listed category's order as given.</summary>
    public static async Task SetCategoryOrdersAsync(HomePortDb db, IReadOnlyList<(int Id, int Order)> items, CancellationToken cancellationToken)
    {
        foreach (var (id, position) in items)
        {
            await db.BookmarkCategories.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Order, position), cancellationToken);
        }
    }

    /// <summary>
    /// The default <c>Unsorted</c> category when there's no category at all (key 0, where bookmarks without a category
    /// point). Returns whether it was created; saves.
    /// </summary>
    public static async Task<bool> EnsureCategoryAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        if (await db.BookmarkCategories.AnyAsync(cancellationToken))
        {
            return false;
        }

        // Key 0 as usual, unless bookmarks of a deleted category still point at it: those stay orphaned.
        var key = await db.Bookmarks.AnyAsync(b => b.CategoryId == 0, cancellationToken) ? (await NewCategoryAsync(db, cancellationToken)).CategoryId : 0;
        db.BookmarkCategories.Add(new BookmarkCategory { Name = UnsortedName, CategoryId = key, Order = 1, IsDefault = true });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // ---- The Bookmarks tab and settings ------------------------------------------------------------------------

    /// <summary>A tab showing the bookmarks page: HomePort's <c>/bookmarks</c> or Organizr's plugin URL.</summary>
    public static bool IsBookmarksTab(Tab tab) =>
        PortalMenu.KindOf(tab.Type, string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url) == TabKind.Bookmarks;

    /// <summary>Every tab that shows the bookmarks page, enabled or not, in menu order.</summary>
    public static async Task<List<Tab>> FindTabsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        [.. (await db.Tabs.AsNoTracking().Where(t => t.Type == TabType.Internal).OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken))
            .Where(IsBookmarksTab)];

    /// <summary>
    /// The Bookmarks tab when none exists yet: enabled, for the default group, in the default category, last in order.
    /// Returns the tabs (existing or created), whether it created one, or an error when the name is taken. Saves.
    /// </summary>
    public static async Task<(List<Tab> Tabs, bool Created, AdminError? Error)> EnsureTabAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var existing = await FindTabsAsync(db, cancellationToken);
        if (existing.Count > 0)
        {
            return (existing, false, null);
        }

        if (await TabRules.CheckNameAsync(db, TabName, 0, cancellationToken) is { } error)
        {
            return ([], false, error);
        }

        var tab = await TabRules.NewAsync(db, cancellationToken);
        tab.Name = TabName;
        tab.Type = TabType.Internal;
        tab.Url = PagePath;
        tab.Image = TabImage;
        tab.Enabled = true;
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(cancellationToken);
        return ([tab], true, null);
    }

    /// <summary>What the Bookmarks page and <c>PATCH /settings/bookmarks</c> save, with its audit entry.</summary>
    public static async Task<AdminError?> SaveSettingsAsync(AdminCall call, bool pluginEnabled, string? header, bool showTitle, CancellationToken cancellationToken)
    {
        var store = call.Services.GetRequiredService<SettingsStore>();
        var before = Fields(await BookmarksSettings.ReadAsync(store, cancellationToken));
        if (await SaveSettingsAsync(store, pluginEnabled, header, showTitle, cancellationToken) is { } error)
        {
            return error;
        }

        var after = Fields(await BookmarksSettings.ReadAsync(store, cancellationToken));
        var changed = ChangedFields.Between(before, after).ConvertAll(name => name == "enabled" ? $"enabled {pluginEnabled}" : name);
        AdminAudit.Add(call, "bookmarks.settings", $"Bookmarks plugin: {ChangedFields.Words(changed)}");
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;

        static object Fields(BookmarksSettings settings) =>
            new { Enabled = settings.PluginEnabled, Header = settings.Header?.Trim() ?? string.Empty, ShowHeader = settings.ShowTitle };
    }

    /// <summary>
    /// Saves the plugin switch and the widget's title into the <c>bookmarks</c> section, keeping every other value in it
    /// (the refresh interval, anything a newer version added) as it is.
    /// </summary>
    public static async Task<AdminError?> SaveSettingsAsync(SettingsStore settings, bool pluginEnabled, string? header, bool showTitle, CancellationToken cancellationToken)
    {
        header = string.IsNullOrWhiteSpace(header) ? null : header.Trim();
        if (header?.Length > HeaderLimit || header?.Any(char.IsControl) == true)
        {
            return AdminApi.ApiBody.FieldError("header", $"Use a title of at most {HeaderLimit} characters.");
        }

        Dictionary<string, JsonNode?> section;
        try
        {
            section = await settings.GetAsync<Dictionary<string, JsonNode?>>(BookmarksSettings.Section, cancellationToken);
        }
        catch (JsonException)
        {
            // Never overwrite what can't be read: the refresh interval and anything else in it would be lost.
            return new AdminError(StatusCodes.Status409Conflict, "The saved bookmark settings can't be read, so they weren't changed.");
        }

        section["pluginEnabled"] = JsonValue.Create(pluginEnabled);
        section["headerToggle"] = JsonValue.Create(showTitle);
        if (header is null)
        {
            section.Remove("header");
        }
        else
        {
            section["header"] = JsonValue.Create(header);
        }

        await settings.SaveAsync(BookmarksSettings.Section, section, cancellationToken);
        return null;
    }

    /// <summary><c>&lt;set&gt;::&lt;name&gt;</c> for icon fonts, for example <c>fontawesome::book</c> or <c>materialize::mdi mdi-home</c>.</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9-]*::[A-Za-z0-9 _.-]{1,100}$")]
    private static partial Regex IconSetReference();
}
