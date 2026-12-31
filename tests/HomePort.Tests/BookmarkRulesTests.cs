using HomePort.Data;
using HomePort.Web.Bookmarks;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

/// <summary>The rules behind the Bookmarks plugin: colours, addresses, icons, defaults and settings.</summary>
public sealed class BookmarkRulesTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("", "https://example.com", "plex", "#123456", "#fff", "Name was not supplied")]
    [InlineData("Docs", "", "plex", "#123456", "#fff", "Address was not supplied")]
    [InlineData("Docs", "example", "plex", "#123456", "#fff", "Address must be an http or https address")]
    [InlineData("Docs", "https://example.com", "", "#123456", "#fff", "Icon was not supplied")]
    [InlineData("Docs", "https://example.com", "plex", "red", "#fff", "Background colour is invalid")]
    [InlineData("Docs", "https://example.com", "plex", "#123456", null, "Text colour was not supplied")]
    public async Task The_admin_page_names_the_fields_as_it_labels_them(string name, string url, string image, string? background, string? text, string expected)
    {
        using var factory = new HomePortFactory();
        var bookmark = new Bookmark { Name = name, Url = url, Image = image, BackgroundColor = background, TextColor = text, GroupId = GroupLevels.User };

        var error = await factory.QueryAsync(db => BookmarkRules.ValidateAsync(db, bookmark, BookmarkRules.Words.Page, Cancel));

        Assert.Equal(expected, error?.Message);
    }

    [Fact]
    public void A_second_drop_builds_on_the_first_before_it_is_saved()
    {
        List<BookmarkCategory> categories = [.. Enumerable.Range(1, 3).Select(id => new BookmarkCategory { Id = id, Name = $"c{id}", CategoryId = id })];
        Assert.Equal([2, 3, 1], BookmarkRules.MoveInList(categories, 1, 2));
        Assert.Equal([3, 1, 2], BookmarkRules.MoveInList(categories, 2, 2));
        Assert.Null(BookmarkRules.MoveInList(categories, 9, 0));

        List<Bookmark> bookmarks = [.. new[] { (1, 1), (4, 2), (2, 1), (3, 1) }.Select(b => new Bookmark { Id = b.Item1, Name = $"m{b.Item1}", Url = "https://x.test", CategoryId = b.Item2 })];
        Assert.Equal([2, 3, 1], BookmarkRules.MoveInList(bookmarks, 1, 1, 2));
        Assert.Equal([3, 1, 2], BookmarkRules.MoveInList(bookmarks, 2, 1, 2));
        // Into another category, first or past its end, or back.
        Assert.Equal([1, 4], BookmarkRules.MoveInList(bookmarks, 1, 2, 0));
        Assert.Equal([1, 4, 3], BookmarkRules.MoveInList(bookmarks, 3, 2, 99));
        Assert.Equal([1, 2], BookmarkRules.MoveInList(bookmarks, 1, 1, 0));
        Assert.Equal([4, 3], bookmarks.Where(b => b.CategoryId == 2).Select(b => b.Id));
        Assert.Null(BookmarkRules.MoveInList(bookmarks, 9, 1, 0));
    }

    [Fact]
    public void Colours_make_a_gradient_darker_left_and_lighter_right()
    {
        var colors = BookmarkColors.From("#123456", "#fff");

        Assert.Equal(new BookmarkColors("#ffffff", "#0d243c", "#123456", "#2a4867", "#597189"), colors);
        Assert.Equal("linear-gradient(90deg, #0d243c 0%, #123456 70%, #2a4867 100%)", colors.Gradient);
        Assert.Equal(BookmarkColors.From(BookmarkColors.FallbackBackground, BookmarkColors.FallbackText), BookmarkColors.From("red;x:expression()", null));
    }

    [Theory]
    [InlineData("#abc", true)]
    [InlineData("#A1B2C3", true)]
    [InlineData(" #a1b2c3 ", true)]
    [InlineData("#abcd", false)]
    [InlineData("abc", false)]
    [InlineData("#ggg", false)]
    [InlineData("red", false)]
    [InlineData("", false)]
    public void Only_hex_colours_are_accepted(string value, bool valid) => Assert.Equal(valid, BookmarkColors.IsHexColor(value));

    [Theory]
    [InlineData("https://docs.example.test/a?b=c", true)]
    [InlineData("http://192.168.1.10:8080", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,hi", false)]
    [InlineData("ftp://files.example.test", false)]
    [InlineData("/relative/path", false)]
    [InlineData("https://", false)]
    [InlineData("https://exa mple.test", false)]
    [InlineData("", false)]
    public void Only_http_and_https_addresses_are_links(string url, bool valid) => Assert.Equal(valid, BookmarkRules.IsWebUrl(url));

    [Theory]
    [InlineData("https://cdn.example.test/icon.png", true)]
    [InlineData("dashboard-icons::plex", true)]
    [InlineData("images/tabs/0123abcd.png", true)]
    [InlineData("fontawesome::book", true)]
    [InlineData("plex", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("<img src=x onerror=alert(1)>", false)]
    [InlineData("images/tabs/../../keys.png", false)]
    [InlineData("https://", false)]
    [InlineData("http://exa mple.test/icon.png", false)]
    [InlineData("url::https:///icon.png", false)]
    [InlineData("", false)]
    public void Icon_references_must_be_something_the_portal_can_show(string reference, bool valid) =>
        Assert.Equal(valid, BookmarkRules.IsIconReference(reference));

    [Fact]
    public void The_page_lists_categories_in_order_without_empty_ones_or_orphans()
    {
        BookmarkCategory[] categories =
        [
            new() { Id = 1, CategoryId = 1, Name = "Work", Order = 2 },
            new() { Id = 2, CategoryId = 2, Name = "Home", Order = 1 },
            new() { Id = 3, CategoryId = 3, Name = "Empty", Order = 3 },
        ];
        Bookmark[] visible =
        [
            new() { Id = 1, Name = "Docs", Url = "https://docs.test", CategoryId = 1 },
            new() { Id = 2, Name = "Router", Url = "javascript:alert(1)", CategoryId = 2 },
            new() { Id = 3, Name = "Lost", Url = "https://lost.test", CategoryId = 9 },
        ];

        var sections = BookmarkPage.Arrange(categories, visible);

        Assert.Equal(["Home", "Work"], sections.Select(s => s.Name));
        Assert.Null(Assert.Single(sections[0].Bookmarks).Url);
        Assert.Equal("https://docs.test", Assert.Single(sections[1].Bookmarks).Url);
    }

    [Fact]
    public void A_broken_http_icon_address_shows_the_generic_icon()
    {
        var section = Assert.Single(BookmarkPage.Arrange(
            [new BookmarkCategory { Id = 1, CategoryId = 1, Name = "Work" }],
            [
                new Bookmark { Id = 1, Name = "Broken", Url = "https://a.test", Image = "http://exa mple.test/x.png", CategoryId = 1 },
                new Bookmark { Id = 2, Name = "Fine", Url = "https://b.test", Image = "https://cdn.example.test/x.png", CategoryId = 1 },
            ]));

        Assert.Equal([TabIcon.FallbackUrl, "https://cdn.example.test/x.png"], section.Bookmarks.Select(b => b.Icon.Url));
    }

    [Fact]
    public async Task Setup_gives_unsorted_a_key_no_orphaned_bookmark_uses()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            // Bookmarks left over from deleted categories 0 and 4.
            db.Bookmarks.Add(new Bookmark { Name = "Orphan", Url = "https://orphan.test", Image = "plex", CategoryId = 0 });
            db.Bookmarks.Add(new Bookmark { Name = "Other orphan", Url = "https://other.test", Image = "plex", CategoryId = 4 });
            await db.SaveChangesAsync(Cancel);

            Assert.True(await BookmarkRules.EnsureCategoryAsync(db, Cancel));
        });

        var unsorted = await factory.QueryAsync(db => db.BookmarkCategories.SingleAsync(Cancel));
        Assert.Equal((BookmarkRules.UnsortedName, 5), (unsorted.Name, unsorted.CategoryId));
    }

    [Fact]
    public async Task Saving_the_settings_keeps_the_rest_of_the_section()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(BookmarksSettings.Section, new { pluginEnabled = false, refreshMs = 120_000, header = "Old" }, Cancel);

            Assert.NotNull(await BookmarkRules.SaveSettingsAsync(settings, true, new string('x', BookmarkRules.HeaderLimit + 1), true, Cancel));
            Assert.Null(await BookmarkRules.SaveSettingsAsync(settings, true, "  ", false, Cancel));

            var saved = await settings.GetAsync<BookmarksSettings>(BookmarksSettings.Section, Cancel);
            Assert.True(saved.PluginEnabled);
            Assert.Null(saved.Header);
            Assert.Equal(BookmarksSettings.DefaultHeader, saved.Title);
            Assert.False(saved.ShowTitle);
            var raw = await settings.GetAsync<Dictionary<string, System.Text.Json.Nodes.JsonNode?>>(BookmarksSettings.Section, Cancel);
            Assert.Equal(120_000, raw["refreshMs"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task Unreadable_settings_count_as_off_and_are_never_overwritten()
    {
        const string Broken = "[\"not\", \"an object\"]";
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = BookmarksSettings.Section, Json = Broken, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
            var settings = new SettingsStore(db, TimeProvider.System);

            Assert.False((await BookmarksSettings.ReadAsync(settings, Cancel)).PluginEnabled);
            Assert.NotNull(await BookmarkRules.SaveSettingsAsync(settings, true, null, true, Cancel));
        });

        Assert.Equal(Broken, await factory.QueryAsync(db => db.Settings.Where(s => s.Name == BookmarksSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
        using var guest = factory.AnonymousClient();
        var page = await CompatCalls.GetAsync(guest, "/api/v2/plugins/bookmark/page");
        page.AssertSuccess(null);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, page.Data.ValueKind);
    }

    [Fact]
    public async Task Moving_a_bookmark_changes_its_category_and_numbers_the_category()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Bookmarks.AddRange(
                new Bookmark { Id = 1, Name = "One", Url = "https://1.test", CategoryId = 1, Order = 5 },
                new Bookmark { Id = 2, Name = "Two", Url = "https://2.test", CategoryId = 2, Order = 1 },
                new Bookmark { Id = 3, Name = "Three", Url = "https://3.test", CategoryId = 2, Order = 2 });
            await db.SaveChangesAsync(Cancel);

            Assert.Null(await BookmarkRules.MoveAsync(db, 1, 2, [2, 1, 3], Cancel));
            Assert.NotNull(await BookmarkRules.MoveAsync(db, 42, 2, [42], Cancel));
        });

        var rows = await factory.QueryAsync(db => db.Bookmarks.OrderBy(b => b.Id).ToListAsync(Cancel));
        Assert.Equal([(2, 2), (2, 1), (2, 3)], rows.Select(b => (b.CategoryId, b.Order)));
    }

    [Fact]
    public async Task The_bookmarks_tab_is_created_once()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            var (first, created, error) = await BookmarkRules.EnsureTabAsync(db, Cancel);
            Assert.True(created);
            Assert.Null(error);
            var tab = Assert.Single(first);
            Assert.Equal((TabType.Internal, "/bookmarks", true, "Bookmarks"), (tab.Type, tab.Url, tab.Enabled, tab.Name));
            Assert.Equal(TabKind.Bookmarks, PortalMenu.KindOf(tab.Type, tab.Url));

            var (again, createdAgain, _) = await BookmarkRules.EnsureTabAsync(db, Cancel);
            Assert.False(createdAgain);
            Assert.Equal(tab.Id, Assert.Single(again).Id);
        });
    }

    [Fact]
    public async Task A_tab_called_bookmarks_that_shows_something_else_is_not_replaced()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "bookmarks", Url = "https://links.example.test", Type = TabType.Iframe, Enabled = true });
            await db.SaveChangesAsync(Cancel);

            var (tabs, created, error) = await BookmarkRules.EnsureTabAsync(db, Cancel);

            Assert.Empty(tabs);
            Assert.False(created);
            Assert.Equal(409, error?.Status);
        });
    }

    [Fact]
    public async Task New_bookmarks_get_the_default_group_and_category_and_go_last()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.BookmarkCategories.Add(new BookmarkCategory { CategoryId = 7, Name = "Links", IsDefault = true });
            db.Bookmarks.Add(new Bookmark { Name = "First", Url = "https://first.test", Order = 12 });
            await db.SaveChangesAsync(Cancel);

            var bookmark = await BookmarkRules.NewAsync(db, Cancel);

            Assert.Equal((GroupLevels.User, 7, false, 13), (bookmark.GroupId, bookmark.CategoryId, bookmark.Enabled, bookmark.Order));
        });
    }
}
