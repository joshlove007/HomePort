using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// Categories, tabs and the Bookmarks plugin's tables.
public sealed partial class OrganizrImport
{
    /// <summary>Organizr's internal tab URLs (data-model.md §5) and the HomePort pages they become.</summary>
    internal static readonly Dictionary<string, string> InternalPages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["api/v2/page/homepage"] = "/homepage",
        ["api/v2/page/settings"] = "/admin",
        ["api/v2/plugins/bookmark/page"] = "/bookmarks",
    };

    private async Task ImportCategoriesAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Categories");
        run.Report.Mappings.Add(new("categories", "Categories (category_id kept unless a HomePort category has it)"));
        var rows = run.Snapshot.Read("categories");
        var categories = await db.Categories.ToListAsync(cancellationToken);
        var madeHere = await MadeInHomePortAsync(run, "category.create", cancellationToken);
        var made = run.Made.Match(MadeCategories, rows, "category_id", categories.ToDictionary(c => c.Id),
            id => categories.Find(c => c.CategoryId == id), (row, c) => !madeHere.Contains(c.Id) && NameIn(row, "category") is { } n && SameName(n, c.Name));
        // One that someone has since handed to a service (Rigging, for example) is that service's.
        var recorded = run.Made.Of(MadeCategories).Values.Concat(made.Values.Select(c => c.Id)).ToHashSet();
        var own = categories.Where(c => !recorded.Contains(c.Id) || c.Owner != ItemOwner.HomePort).ToHashSet();
        count.Kept = own.Count;
        // Keys HomePort's tabs point at are taken too, so a tab of a deleted category doesn't land in an imported one.
        var ownTabs = await db.Tabs.Where(t => !run.Made.Of(MadeTabs).Values.Contains(t.Id)).Select(t => new { t.Id, t.CategoryId }).ToListAsync(cancellationToken);
        var takenKeys = own.Select(c => c.CategoryId).Concat(run.Made.BeforeRecord ? [] : ownTabs.Select(t => t.CategoryId)).ToHashSet();
        var nextKey = categories.Select(c => c.CategoryId).Concat(ownTabs.Select(t => t.CategoryId)).Concat(rows.Select(row => Int(row, "category_id") ?? 0)).DefaultIfEmpty(0).Max() + 1;
        var ownDefault = own.FirstOrDefault(c => c.IsDefault);
        var moved = new List<string>();
        var imported = new List<(int Id, Category Category)>();
        foreach (var row in rows)
        {
            count.Read++;
            var key = Int(row, "category_id");
            var name = Name(row.GetValueOrDefault("category"), 50, "Category", run.Report);
            if (key is not { } categoryId || name is null)
            {
                count.Skipped++;
                run.Report.Warn($"Skipped a category without a usable name or category_id (row {Text(row, "id")}).");
                continue;
            }

            var category = made.GetValueOrDefault(categoryId);
            // 0 is Unsorted on both sides.
            if ((category is not null && own.Contains(category)) || (categoryId == 0 && own.Any(c => c.CategoryId == 0)))
            {
                run.Categories[categoryId] = category?.CategoryId ?? 0;
                count.Skipped++;
                continue;
            }

            var unique = UniqueName(name, 50, candidate => categories.Any(c => c != category && SameName(c.Name, candidate)));
            if (unique != name)
            {
                run.Report.Warn($"Category name '{name}' is already used, so Organizr's is named '{unique}'.");
                name = unique;
            }

            if (category is null)
            {
                // The row id is HomePort's own (the database assigns it); tabs refer to CategoryId, which is kept.
                category = new Category { CategoryId = categoryId, Name = name };
                if (categoryId != 0 && (takenKeys.Contains(categoryId) || categories.Exists(c => c.CategoryId == categoryId)))
                {
                    category.CategoryId = nextKey++;
                    moved.Add($"'{name}'");
                }

                db.Categories.Add(category);
                categories.Add(category);
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

            category.Name = name;
            category.Order = Int(row, "order") ?? 0;
            category.Image = run.Images.Map(Text(row, "image"), $"category '{name}'");
            category.IsDefault = Flag(row, "default") && ownDefault is null;
            run.Categories[categoryId] = category.CategoryId;
            imported.Add((categoryId, category));
        }

        WarnList(run, "Categories with a new id, because one made in HomePort has theirs: ", moved, ". Their tabs follow them.");

        // Exactly one default category (§D.10).
        if (imported.Count > 0 && ownDefault is null)
        {
            var flagged = categories.Where(c => c.IsDefault).OrderBy(c => c.Order).ToList();
            var chosen = flagged.FirstOrDefault() ?? categories.Find(c => c.CategoryId == 0) ?? categories.OrderBy(c => c.Order).First();
            if (flagged.Count != 1)
            {
                run.Report.Warn($"{flagged.Count} categories were marked as the default; '{chosen.Name}' is now.");
            }

            categories.ForEach(c => c.IsDefault = c == chosen);
        }

        await db.SaveChangesAsync(cancellationToken);
        imported.ForEach(c => run.Made.Of(MadeCategories)[c.Id] = c.Category.Id);
    }

    private async Task ImportTabsAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Tabs");
        run.Report.Mappings.Add(new("tabs", "Tabs (order, group ranges and types kept, and ids unless HomePort has used them; internal pages mapped to HomePort pages)"));
        var tabs = await db.Tabs.ToDictionaryAsync(t => t.Id, cancellationToken);
        var rows = run.Snapshot.Read("tabs");
        var madeHere = await MadeInHomePortAsync(run, "tab.create", cancellationToken);
        var made = run.Made.Match(MadeTabs, rows, "id", tabs, tabs.GetValueOrDefault,
            (row, t) => !madeHere.Contains(t.Id) && ((NameIn(row, "name") is { } n && SameName(n, t.Name)) || (Text(row, "url") is { } u && u == t.Url)));
        var madeIds = run.Made.Of(MadeTabs);
        var recorded = madeIds.Values.Concat(made.Values.Select(t => t.Id)).ToHashSet();
        // The gate, Dock or a service has set up its own address on these since.
        var inUse = await TabsInUseAsync(cancellationToken);
        var own = tabs.Values.Where(t => !recorded.Contains(t.Id) || t.Owner != ItemOwner.HomePort || inUse.Contains(t.Id)).ToHashSet();
        count.Kept = own.Count;
        var ownDefault = own.FirstOrDefault(t => t.IsDefault);
        // As for users: an id a deleted tab may have had could still be named by what was set up for that tab.
        var firstUnused = await FirstUnusedIdAsync("Tabs", tabs.Keys, cancellationToken);
        var nextId = await FirstUnusedIdAsync("Tabs", tabs.Keys.Concat(rows.Select(row => Int(row, "id") ?? 0)), cancellationToken);
        var moved = new List<string>();
        var leftAlone = new List<string>();
        foreach (var row in rows)
        {
            count.Read++;
            var id = Int(row, "id");
            var name = Name(row.GetValueOrDefault("name"), 50, "Tab", run.Report);
            var url = Text(row, "url");
            var localUrl = Text(row, "url_local");
            if (id is not > 0 || name is null || url?.Length > 2000 || localUrl?.Length > 2000)
            {
                count.Skipped++;
                run.Report.Warn($"Skipped tab {name ?? Text(row, "id")}: no usable id or name, or a URL longer than 2000 characters.");
                continue;
            }

            var tab = made.GetValueOrDefault(id.Value);
            if (tab is not null && own.Contains(tab))
            {
                count.Skipped++;
                leftAlone.Add($"'{tab.Name}'");
                continue;
            }

            var unique = UniqueName(name, 50, candidate => tabs.Values.Any(t => t != tab && SameName(t.Name, candidate)));
            if (unique != name)
            {
                run.Report.Warn($"Tab name '{name}' is already used, so Organizr's is named '{unique}'.");
                name = unique;
            }

            if (tab is null)
            {
                tab = new Tab { Id = id.Value < firstUnused ? nextId++ : id.Value, Name = name };
                if (tab.Id != id.Value)
                {
                    moved.Add($"'{name}'");
                }

                db.Tabs.Add(tab);
                tabs[tab.Id] = tab;
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

            madeIds[id.Value] = tab.Id;
            tab.Name = name;
            tab.Enabled = Flag(row, "enabled");
            tab.Type = Int(row, "type") switch
            {
                0 => TabType.Internal,
                1 or null => TabType.Iframe,
                2 or 3 => TabType.NewWindow,
                _ => TabType.Iframe,
            };

            if (tab.Type == TabType.Internal)
            {
                // The URL the tab actually uses: url, else url_local.
                var page = (url ?? localUrl)?.Split('?', '#')[0].TrimStart('/');
                if (page is not null && InternalPages.TryGetValue(page, out var homePortPage))
                {
                    url = homePortPage;
                    localUrl = null;
                }
                else
                {
                    run.Report.Warn($"Tab '{name}' opens an Organizr page HomePort doesn't have; it's imported disabled.");
                    tab.Enabled = false;
                }
            }
            else if (!HasUsableHost(url ?? localUrl))
            {
                run.Report.Warn($"Tab '{name}' has an address with a host name that isn't valid; it's imported disabled. Correct the address at Admin > Tabs.");
                tab.Enabled = false;
            }
            else if (!HasUsableHost(localUrl))
            {
                run.Report.Warn($"Tab '{name}' is imported without its local address: the host name in it isn't valid.");
                localUrl = null;
            }

            var organizrCategory = Int(row, "category_id") ?? 0;
            if (!run.Categories.TryGetValue(organizrCategory, out var categoryId) && organizrCategory != 0)
            {
                run.Report.Warn($"Tab '{name}' is in category {organizrCategory}, which doesn't exist; it's Unsorted now.");
            }

            tab.Url = url;
            tab.LocalUrl = localUrl;
            tab.CategoryId = categoryId;
            tab.GroupId = Int(row, "group_id") ?? GroupLevels.User;
            tab.GroupIdMax = Int(row, "group_id_max") ?? 0;
            tab.AddToAdmin = Flag(row, "add_to_admin");
            tab.IsDefault = Flag(row, "default") && ownDefault is null;
            tab.Order = Int(row, "order") ?? 0;
            tab.Image = run.Images.Map(Text(row, "image"), $"tab '{name}'");
            tab.Splash = Flag(row, "splash");
            tab.Ping = Flag(row, "ping");
            tab.PingUrl = Cut(Text(row, "ping_url"), 2000);
            tab.Timeout = Int(row, "timeout") is { } timeout && Enum.IsDefined((TabTimeout)timeout) ? (TabTimeout)timeout : TabTimeout.None;
            tab.TimeoutMs = Int(row, "timeout_ms") ?? 0;
            tab.Preload = Flag(row, "preload");
        }

        WarnList(run, "Tabs with a new id, because one in HomePort has or had theirs: ", moved, ". HomePort's tabs stay as they are.");
        WarnList(run, "Imported tabs left as they are, because the gate, Dock or another service uses them now: ", leftAlone, ".");
        var defaults = tabs.Values.Where(t => t.IsDefault).OrderBy(t => t.Order).ToList();
        if (defaults.Count > 1)
        {
            run.Report.Warn($"{defaults.Count} tabs were marked as the start-up tab; '{defaults[0].Name}' is now.");
            defaults.Skip(1).ToList().ForEach(t => t.IsDefault = false);
        }

        if (own.Count > 0 && ownDefault is null && defaults.Count > 0 && !recorded.Contains(defaults[0].Id))
        {
            run.Report.Info($"'{defaults[0].Name}' opens first now, as in Organizr: no HomePort tab was chosen for that.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private const string DockSection = "tabs.dock";

    /// <summary>
    /// Tabs an app behind the gate belongs to, or that are docked (<see cref="DockSection"/>, by tab id): every tab when nobody can
    /// tell which those are.
    /// </summary>
    private async Task<HashSet<int>> TabsInUseAsync(CancellationToken cancellationToken)
    {
        var ids = await db.GatedApps.Where(a => a.TabId != null).Select(a => a.TabId!.Value).ToHashSetAsync(cancellationToken);
        var docks = await db.Settings.AsNoTracking().Where(s => s.Name == DockSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        if (docks is not null && !canRead(DockSection, docks))
        {
            return await db.Tabs.Select(tab => tab.Id).ToHashSetAsync(cancellationToken);
        }

        if (docks is null)
        {
            return ids;
        }

        // pairAgain: their app has to pair again after a repair.
        foreach (var apps in new[] { ParseObject(docks)["apps"], ParseObject(docks)["pairAgain"] }.OfType<JsonObject>())
        {
            ids.UnionWith(apps.Select(a => int.TryParse(a.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0));
        }

        return ids;
    }

    private async Task ImportBookmarksAsync(Run run, CancellationToken cancellationToken)
    {
        var categoryRows = run.Snapshot.Read("BOOKMARK-categories");
        var bookmarkRows = run.Snapshot.Read("BOOKMARK-tabs");
        if (categoryRows.Count + bookmarkRows.Count == 0)
        {
            return;
        }

        var categoryCount = run.Report.Count("Bookmark categories");
        var bookmarkCount = run.Report.Count("Bookmarks");
        categoryCount.Read = categoryRows.Count;
        bookmarkCount.Read = bookmarkRows.Count;
        if (Loose.Bool(run.Config.Values.GetValueOrDefault("BOOKMARK-enabled")) != true)
        {
            categoryCount.Skipped = categoryRows.Count;
            bookmarkCount.Skipped = bookmarkRows.Count;
            run.Report.Info("The Bookmarks plugin is off in Organizr, so its bookmarks weren't imported.");
            return;
        }

        run.Report.Mappings.Add(new("BOOKMARK-categories, BOOKMARK-tabs", "Bookmark categories and Bookmarks (ids kept unless HomePort has used them)"));
        var categories = await db.BookmarkCategories.ToListAsync(cancellationToken);
        var bookmarks = await db.Bookmarks.ToDictionaryAsync(b => b.Id, cancellationToken);
        var categoriesHere = await MadeInHomePortAsync(run, "bookmark-category.create", cancellationToken);
        var bookmarksHere = await MadeInHomePortAsync(run, "bookmark.create", cancellationToken);
        var madeCategories = run.Made.Match(MadeBookmarkCategories, categoryRows, "category_id", categories.ToDictionary(c => c.Id),
            id => categories.Find(c => c.CategoryId == id), (row, c) => !categoriesHere.Contains(c.Id) && NameIn(row, "category") is { } n && SameName(n, c.Name));
        var madeBookmarks = run.Made.Match(MadeBookmarks, bookmarkRows, "id", bookmarks, bookmarks.GetValueOrDefault,
            (row, b) => !bookmarksHere.Contains(b.Id) && ((NameIn(row, "name") is { } n && n == b.Name) || Text(row, "url") == b.Url));
        var recordedCategories = run.Made.Of(MadeBookmarkCategories).Values.Concat(madeCategories.Values.Select(c => c.Id)).ToHashSet();
        var recordedBookmarks = run.Made.Of(MadeBookmarks).Values.Concat(madeBookmarks.Values.Select(b => b.Id)).ToHashSet();
        var ownCategories = categories.Where(c => !recordedCategories.Contains(c.Id)).ToHashSet();
        var ownBookmarks = bookmarks.Values.Where(b => !recordedBookmarks.Contains(b.Id)).ToList();
        categoryCount.Kept = ownCategories.Count;
        bookmarkCount.Kept = ownBookmarks.Count;
        var ownDefault = ownCategories.FirstOrDefault(c => c.IsDefault);
        var takenKeys = ownCategories.Select(c => c.CategoryId).Concat(ownBookmarks.Select(b => b.CategoryId)).ToHashSet();
        var nextKey = categories.Select(c => c.CategoryId).Concat(takenKeys).Concat(categoryRows.Select(row => Int(row, "category_id") ?? 0)).DefaultIfEmpty(0).Max() + 1;
        var keys = new Dictionary<int, int>();
        var imported = new List<(int Id, BookmarkCategory Category)>();
        foreach (var row in categoryRows)
        {
            var key = Int(row, "category_id");
            var name = Name(row.GetValueOrDefault("category"), 50, "Bookmark category", run.Report);
            if (key is not { } categoryId || name is null)
            {
                categoryCount.Skipped++;
                continue;
            }

            var category = madeCategories.GetValueOrDefault(categoryId);
            if (category is null && ownDefault is not null && Flag(row, "default") && SameName(ownDefault.Name, name))
            {
                // Both sides start with an Unsorted one: HomePort's takes the bookmarks.
                keys[categoryId] = ownDefault.CategoryId;
                categoryCount.Skipped++;
                continue;
            }

            name = UniqueName(name, 50, candidate => categories.Any(c => c != category && SameName(c.Name, candidate)));

            if (category is null)
            {
                category = new BookmarkCategory { CategoryId = takenKeys.Contains(categoryId) || categories.Exists(c => c.CategoryId == categoryId) ? nextKey++ : categoryId, Name = name };
                db.BookmarkCategories.Add(category);
                categories.Add(category);
                categoryCount.Created++;
            }
            else
            {
                categoryCount.Updated++;
            }

            category.Name = name;
            category.Order = Int(row, "order") ?? 0;
            category.IsDefault = Flag(row, "default") && ownDefault is null;
            keys[categoryId] = category.CategoryId;
            imported.Add((categoryId, category));
        }

        if (categories.Count > 0 && ownDefault is null)
        {
            var flagged = categories.Where(c => c.IsDefault).OrderBy(c => c.Order).ToList();
            var chosen = flagged.FirstOrDefault() ?? categories.OrderBy(c => c.Order).First();
            if (flagged.Count != 1)
            {
                run.Report.Warn($"{flagged.Count} bookmark categories were marked as the default; '{chosen.Name}' is now.");
            }

            categories.ForEach(c => c.IsDefault = c == chosen);
        }

        var defaultCategory = categories.Find(c => c.IsDefault)?.CategoryId;
        var firstUnused = await FirstUnusedIdAsync("Bookmarks", bookmarks.Keys, cancellationToken);
        var nextId = await FirstUnusedIdAsync("Bookmarks", bookmarks.Keys.Concat(bookmarkRows.Select(row => Int(row, "id") ?? 0)), cancellationToken);
        var moved = new List<string>();
        foreach (var row in bookmarkRows)
        {
            var id = Int(row, "id");
            var name = Name(row.GetValueOrDefault("name"), 50, "Bookmark", run.Report);
            var url = Text(row, "url");
            if (id is not > 0 || name is null || url is null || url.Length > 2000)
            {
                bookmarkCount.Skipped++;
                run.Report.Warn($"Skipped bookmark {name ?? Text(row, "id")}: no usable id, name or URL.");
                continue;
            }

            if (!madeBookmarks.TryGetValue(id.Value, out var bookmark))
            {
                bookmark = new Bookmark { Id = id.Value < firstUnused ? nextId++ : id.Value, Name = name, Url = url };
                if (bookmark.Id != id.Value)
                {
                    moved.Add($"'{name}'");
                }

                db.Bookmarks.Add(bookmark);
                bookmarks[bookmark.Id] = bookmark;
                bookmarkCount.Created++;
            }
            else
            {
                bookmarkCount.Updated++;
            }

            var organizrCategory = Int(row, "category_id") ?? 0;
            if (!keys.TryGetValue(organizrCategory, out var categoryId) && defaultCategory is not null)
            {
                run.Report.Warn($"Bookmark '{name}' is in bookmark category {organizrCategory}, which doesn't exist; moved to the default one.");
                categoryId = defaultCategory.Value;
            }

            run.Made.Of(MadeBookmarks)[id.Value] = bookmark.Id;
            bookmark.Name = name;
            bookmark.Url = url;
            bookmark.CategoryId = categoryId;
            bookmark.Order = Int(row, "order") ?? 0;
            bookmark.Enabled = Flag(row, "enabled");
            bookmark.GroupId = Int(row, "group_id") ?? GroupLevels.User;
            bookmark.Image = run.Images.Map(Text(row, "image"), $"bookmark '{name}'");
            bookmark.BackgroundColor = Cut(Text(row, "background_color"), 50);
            bookmark.TextColor = Cut(Text(row, "text_color"), 50);
        }

        WarnList(run, "Bookmarks with a new id, because one in HomePort has or had theirs: ", moved, ". HomePort's bookmarks stay as they are.");
        await db.SaveChangesAsync(cancellationToken);
        imported.ForEach(c => run.Made.Of(MadeBookmarkCategories)[c.Id] = c.Category.Id);
    }

    /// <summary>
    /// False only for a web address whose host name isn't valid (HomePort's own editor refuses those too). URL variables
    /// stand for anything.
    /// </summary>
    internal static bool HasUsableHost(string? address)
    {
        address = UrlVariable().Replace(address?.Trim() ?? string.Empty, "x");
        address = address.StartsWith("//", StringComparison.Ordinal) ? "https:" + address : address;
        return !Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || uri.HasValidHost();
    }

    [GeneratedRegex(@"\{[a-z_]+\}")]
    private static partial Regex UrlVariable();
}
