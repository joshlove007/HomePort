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
        run.Report.Mappings.Add(new("categories", "Categories (category_id kept)"));
        var categories = await db.Categories.ToListAsync(cancellationToken);
        var imported = new List<Category>();
        foreach (var row in run.Snapshot.Read("categories"))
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

            var category = categories.Find(c => c.CategoryId == categoryId);
            if (categories.Any(c => c != category && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                var unique = Unique(name, categoryId, 50);
                run.Report.Warn($"Category name '{name}' is already used, so category {categoryId} is named '{unique}'.");
                name = unique;
            }

            if (category is null)
            {
                category = new Category { CategoryId = categoryId, Name = name };
                // Keep Organizr's row id too when it's free: the category routes use it.
                if (Int(row, "id") is { } rowId && rowId > 0 && categories.All(c => c.Id != rowId))
                {
                    category.Id = rowId;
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
            category.IsDefault = Flag(row, "default");
            imported.Add(category);
        }

        // Exactly one default category (§D.10).
        if (imported.Count > 0)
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
    }

    private async Task ImportTabsAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Tabs");
        run.Report.Mappings.Add(new("tabs", "Tabs (ids, order, group ranges and types kept; internal pages mapped to HomePort pages)"));
        var tabs = await db.Tabs.ToDictionaryAsync(t => t.Id, cancellationToken);
        var categoryIds = await db.Categories.Select(c => c.CategoryId).ToHashSetAsync(cancellationToken);
        foreach (var row in run.Snapshot.Read("tabs"))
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

            var tabId = id.Value;
            if (tabs.Values.Any(t => t.Id != tabId && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                var unique = Unique(name, tabId, 50);
                run.Report.Warn($"Tab name '{name}' is already used, so tab {tabId} is named '{unique}'.");
                name = unique;
            }

            if (!tabs.TryGetValue(tabId, out var tab))
            {
                tab = new Tab { Id = tabId, Name = name };
                db.Tabs.Add(tab);
                tabs[tabId] = tab;
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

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
                var page = url?.Split('?', '#')[0].TrimStart('/');
                if (page is not null && InternalPages.TryGetValue(page, out var homePortPage))
                {
                    url = homePortPage;
                }
                else
                {
                    run.Report.Warn($"Tab '{name}' opens an Organizr page HomePort doesn't have; it's imported disabled.");
                    tab.Enabled = false;
                }
            }

            var categoryId = Int(row, "category_id") ?? 0;
            if (categoryId != 0 && !categoryIds.Contains(categoryId))
            {
                run.Report.Warn($"Tab '{name}' is in category {categoryId}, which doesn't exist; it's Unsorted now.");
                categoryId = 0;
            }

            tab.Url = url;
            tab.LocalUrl = localUrl;
            tab.CategoryId = categoryId;
            tab.GroupId = Int(row, "group_id") ?? GroupLevels.User;
            tab.GroupIdMax = Int(row, "group_id_max") ?? 0;
            tab.AddToAdmin = Flag(row, "add_to_admin");
            tab.IsDefault = Flag(row, "default");
            tab.Order = Int(row, "order") ?? 0;
            tab.Image = run.Images.Map(Text(row, "image"), $"tab '{name}'");
            tab.Splash = Flag(row, "splash");
            tab.Ping = Flag(row, "ping");
            tab.PingUrl = Cut(Text(row, "ping_url"), 2000);
            tab.Timeout = Int(row, "timeout") is { } timeout && Enum.IsDefined((TabTimeout)timeout) ? (TabTimeout)timeout : TabTimeout.None;
            tab.TimeoutMs = Int(row, "timeout_ms") ?? 0;
            tab.Preload = Flag(row, "preload");
        }

        var defaults = tabs.Values.Where(t => t.IsDefault).OrderBy(t => t.Order).ToList();
        if (defaults.Count > 1)
        {
            run.Report.Warn($"{defaults.Count} tabs were marked as the start-up tab; '{defaults[0].Name}' is now.");
            defaults.Skip(1).ToList().ForEach(t => t.IsDefault = false);
        }

        await db.SaveChangesAsync(cancellationToken);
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

        run.Report.Mappings.Add(new("BOOKMARK-categories, BOOKMARK-tabs", "Bookmark categories and Bookmarks (ids kept)"));
        var categories = await db.BookmarkCategories.ToListAsync(cancellationToken);
        foreach (var row in categoryRows)
        {
            var key = Int(row, "category_id");
            var name = Name(row.GetValueOrDefault("category"), 50, "Bookmark category", run.Report);
            if (key is not { } categoryId || name is null)
            {
                categoryCount.Skipped++;
                continue;
            }

            var category = categories.Find(c => c.CategoryId == categoryId);
            if (categories.Any(c => c != category && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                name = Unique(name, categoryId, 50);
            }

            if (category is null)
            {
                category = new BookmarkCategory { CategoryId = categoryId, Name = name };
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
            category.IsDefault = Flag(row, "default");
        }

        if (categories.Count > 0)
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
        var bookmarks = await db.Bookmarks.ToDictionaryAsync(b => b.Id, cancellationToken);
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

            if (!bookmarks.TryGetValue(id.Value, out var bookmark))
            {
                bookmark = new Bookmark { Id = id.Value, Name = name, Url = url };
                db.Bookmarks.Add(bookmark);
                bookmarks[id.Value] = bookmark;
                bookmarkCount.Created++;
            }
            else
            {
                bookmarkCount.Updated++;
            }

            var categoryId = Int(row, "category_id") ?? 0;
            if (!categories.Exists(c => c.CategoryId == categoryId) && defaultCategory is not null)
            {
                run.Report.Warn($"Bookmark '{name}' is in bookmark category {categoryId}, which doesn't exist; moved to the default one.");
                categoryId = defaultCategory.Value;
            }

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

        await db.SaveChangesAsync(cancellationToken);
    }
}
