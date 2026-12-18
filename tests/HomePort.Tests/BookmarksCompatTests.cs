using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Bookmarks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>The Bookmarks plugin's Organizr routes, docs/spec/api/plugins.md "Bookmarks plugin".</summary>
public sealed class BookmarksCompatTests : IDisposable
{
    private const string Base = "/api/v2/plugins/bookmark";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private Task EnablePluginAsync(bool enabled = true) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(BookmarksSettings.Section, new { pluginEnabled = enabled }, Cancel));

    private async Task<HttpClient> ClientAsync(string name, int groupId) => await _factory.SignedInClientAsync(await _factory.AddUserAsync(name, groupId));

    private static object Valid(string name) => new { name, url = "https://docs.example.test", image = "dashboard-icons::bookstack", background_color = "#123456", text_color = "#fff" };

    [Fact]
    public async Task Every_route_does_nothing_while_the_plugin_is_off()
    {
        using var guest = _factory.AnonymousClient();
        using var coAdmin = await ClientAsync("off-co", GroupLevels.CoAdmin);

        foreach (var result in new[]
                 {
                     await GetAsync(guest, Base + "/page"),
                     await GetAsync(guest, Base + "/tabs"),
                     await GetAsync(coAdmin, Base + "/setup/tab"),
                     await PostAsync(coAdmin, Base + "/tabs", Valid("Off")),
                     await DeleteAsync(guest, Base + "/categories/1"),
                 })
        {
            result.AssertSuccess(null);
            Assert.Equal(JsonValueKind.Null, result.Data.ValueKind);
        }

        Assert.False(await _factory.QueryAsync(db => db.Bookmarks.AnyAsync(Cancel)));
        Assert.False(await _factory.QueryAsync(db => db.Tabs.AnyAsync(Cancel)));
    }

    [Fact]
    public async Task Creating_a_bookmark_checks_each_field_in_turn()
    {
        await EnablePluginAsync();
        using var coAdmin = await ClientAsync("create-co", GroupLevels.CoAdmin);
        using var user = await ClientAsync("create-user", GroupLevels.User);
        (await GetAsync(coAdmin, Base + "/setup/category")).AssertSuccess("Category created");

        (await PostAsync(user, Base + "/tabs", Valid("Nope"))).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await PostAsync(coAdmin, Base + "/tabs", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "no data was sent");
        (await PostAsync(coAdmin, Base + "/tabs", new { url = "https://x.test" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab name was not supplied");
        (await PostAsync(coAdmin, Base + "/tabs", Valid(new string('n', 51)))).AssertError(HttpStatusCode.Conflict, "String is over limit of: 50");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab url was not supplied");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "javascript:alert(1)" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Tab url must be an http or https address");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "https://x.test" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab image was not supplied");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "https://x.test", image = "<svg onload=alert(1)>" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Tab image is invalid");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "https://x.test", image = "plex" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Tab background color was not supplied");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "https://x.test", image = "plex", background_color = "red" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Tab background color is invalid");
        (await PostAsync(coAdmin, Base + "/tabs", new { name = "Docs", url = "https://x.test", image = "plex", background_color = "#123", text_color = "#12" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Tab text color is invalid");

        (await PostAsync(coAdmin, Base + "/tabs", Valid("Docs"))).AssertSuccess("Tab added");
        (await PostAsync(coAdmin, Base + "/tabs", Valid("DOCS"))).AssertError(HttpStatusCode.Conflict, "Tab name: DOCS is already taken");

        var bookmark = await _factory.QueryAsync(db => db.Bookmarks.SingleAsync(Cancel));
        var unsorted = await _factory.QueryAsync(db => db.BookmarkCategories.SingleAsync(Cancel));
        Assert.Equal((false, GroupLevels.User, unsorted.CategoryId, 1), (bookmark.Enabled, bookmark.GroupId, bookmark.CategoryId, bookmark.Order));
        Assert.Single(await _factory.AuditAsync("bookmark.create"));
    }

    [Fact]
    public async Task Bookmarks_can_be_listed_read_updated_reordered_and_deleted()
    {
        await EnablePluginAsync();
        await _factory.UpdateAsync(async db =>
        {
            db.BookmarkCategories.Add(new BookmarkCategory { CategoryId = 1, Name = "Links", IsDefault = true });
            db.Bookmarks.AddRange(
                new Bookmark { Id = 10, Name = "Tom & Jerry", Url = "https://a.test", Order = 2, GroupId = GroupLevels.SuperUser, Image = "plex", BackgroundColor = "#000", TextColor = "#fff" },
                new Bookmark { Id = 11, Name = "Second", Url = "https://b.test", Order = 1, Image = "plex", BackgroundColor = "#000", TextColor = "#fff" });
            await db.SaveChangesAsync(Cancel);
        });
        using var coAdmin = await ClientAsync("crud-co", GroupLevels.CoAdmin);
        using var power = await ClientAsync("crud-power", GroupLevels.PowerUser);

        using (var response = await coAdmin.GetAsync(new Uri(Base + "/tabs", UriKind.Relative), Cancel))
        {
            Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
            var data = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("response").GetProperty("data");
            Assert.Equal(["Second", "Tom &amp; Jerry"], data.GetProperty("tabs").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
            Assert.Equal(1, data.GetProperty("categories")[0].GetProperty("default").GetInt32());
            Assert.Contains(data.GetProperty("groups").EnumerateArray(), g => g.GetProperty("group_id").GetInt32() == GroupLevels.Guest);
        }

        Assert.Equal(
            (await GetAsync(coAdmin, Base + "/tabs")).Data.GetRawText(),
            (await GetAsync(coAdmin, Base + "/categories")).Data.GetRawText());
        (await GetAsync(power, Base + "/tabs")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        // One bookmark: only callers its group allows.
        (await GetAsync(power, Base + "/tabs/10")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        var one = await GetAsync(coAdmin, Base + "/tabs/10");
        one.AssertSuccess(null);
        Assert.Equal("#000", one.Data.GetProperty("background_color").GetString());
        (await GetAsync(coAdmin, Base + "/tabs/99")).AssertError(HttpStatusCode.NotFound, "id not found");

        (await PutAsync(coAdmin, Base + "/tabs/10", new { text_color = "white" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab text color is invalid");
        (await PutAsync(coAdmin, Base + "/tabs/10", new { url = "file:///etc/passwd" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab url must be an http or https address");
        (await PutAsync(coAdmin, Base + "/tabs/10", new { name = "second" })).AssertError(HttpStatusCode.Conflict, "Tab name: second is already taken");
        (await PutAsync(coAdmin, Base + "/tabs/10", new { name = "Renamed", enabled = 1, group_id = 999 })).AssertSuccess("Tab info updated");
        (await PutAsync(coAdmin, Base + "/tabs/99", new { name = "Ghost" })).AssertError(HttpStatusCode.NotFound, "No tab info found");
        var renamed = await _factory.QueryAsync(db => db.Bookmarks.SingleAsync(b => b.Id == 10, Cancel));
        Assert.Equal(("Renamed", true, GroupLevels.Guest, "#000"), (renamed.Name, renamed.Enabled, renamed.GroupId, renamed.BackgroundColor));

        (await PutAsync(coAdmin, Base + "/tabs", new[] { new { id = 10, order = 1 }, new { id = 11, order = 2 } })).AssertSuccess("Tab Order updated");
        (await PutAsync(coAdmin, Base + "/tabs", new object[] { new { id = 11, order = 5 }, new { id = 10 } })).AssertError(HttpStatusCode.UnprocessableEntity, "data is malformed");
        var orders = await _factory.QueryAsync(db => db.Bookmarks.OrderBy(b => b.Id).Select(b => b.Order).ToListAsync(Cancel));
        Assert.Equal([1, 5], orders);

        (await DeleteAsync(coAdmin, Base + "/tabs/11")).AssertSuccess(null, HttpStatusCode.NoContent);
        (await DeleteAsync(coAdmin, Base + "/tabs/11")).AssertError(HttpStatusCode.NotFound, "id not found");
        Assert.Equal([10], await _factory.QueryAsync(db => db.Bookmarks.Select(b => b.Id).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Exactly_one_category_is_the_default_and_deleting_one_leaves_its_bookmarks()
    {
        await EnablePluginAsync();
        using var coAdmin = await ClientAsync("cat-co", GroupLevels.CoAdmin);

        (await PostAsync(coAdmin, Base + "/categories", new { category = "Work" })).AssertSuccess("Category added");
        (await PostAsync(coAdmin, Base + "/categories", new { category = "Home", @default = 1 })).AssertSuccess("Category added");
        (await PostAsync(coAdmin, Base + "/categories", new { category = "WORK" })).AssertError(HttpStatusCode.Conflict, "Category name: WORK is already taken");
        (await PostAsync(coAdmin, Base + "/categories", new { category = new string('c', 51) })).AssertError(HttpStatusCode.Conflict, "String is over limit of: 50");
        (await PostAsync(coAdmin, Base + "/categories", new { @default = 1 })).AssertError(HttpStatusCode.UnprocessableEntity, "Category name was not supplied");

        var categories = await _factory.QueryAsync(db => db.BookmarkCategories.OrderBy(c => c.CategoryId).ToListAsync(Cancel));
        Assert.Equal([("Work", 1, false, 1), ("Home", 2, true, 2)], categories.Select(c => (c.Name, c.CategoryId, c.IsDefault, c.Order)));
        var home = categories[1];
        await _factory.UpdateAsync(async db =>
        {
            db.Bookmarks.Add(new Bookmark { Name = "In home", Url = "https://home.test", CategoryId = home.CategoryId });
            await db.SaveChangesAsync(Cancel);
        });

        (await PutAsync(coAdmin, Base + $"/categories/{home.Id}", new { category = "House" })).AssertSuccess("Category info updated");
        (await PutAsync(coAdmin, Base + "/categories/999", new { category = "Ghost" })).AssertError(HttpStatusCode.NotFound, "No category info found");
        (await PutAsync(coAdmin, Base + "/categories", new[] { new { id = home.Id, order = 1 }, new { id = categories[0].Id, order = 2 } })).AssertSuccess("Category Order updated");
        (await DeleteAsync(coAdmin, Base + $"/categories/{home.Id}")).AssertSuccess(null, HttpStatusCode.NoContent);
        (await DeleteAsync(coAdmin, Base + $"/categories/{home.Id}")).AssertError(HttpStatusCode.NotFound, "id not found");

        var work = await _factory.QueryAsync(db => db.BookmarkCategories.SingleAsync(Cancel));
        Assert.True(work.IsDefault);
        Assert.Equal(2, work.Order);
        Assert.Equal(home.CategoryId, (await _factory.QueryAsync(db => db.Bookmarks.SingleAsync(Cancel))).CategoryId);

        // A new category never adopts the orphaned bookmarks of the deleted one.
        (await PostAsync(coAdmin, Base + "/categories", new { category = "New" })).AssertSuccess("Category added");
        Assert.Equal(3, (await _factory.QueryAsync(db => db.BookmarkCategories.SingleAsync(c => c.Name == "New", Cancel))).CategoryId);
    }

    [Fact]
    public async Task Setup_creates_the_tab_and_the_category_once_and_only_from_homeport_itself()
    {
        await EnablePluginAsync();
        using var coAdmin = await ClientAsync("setup-co", GroupLevels.CoAdmin);
        using var user = await ClientAsync("setup-user", GroupLevels.User);

        using (var image = new HttpRequestMessage(HttpMethod.Get, new Uri(Base + "/setup/tab", UriKind.Relative)))
        {
            image.Headers.Add("Sec-Fetch-Site", "cross-site");
            (await SendAsync(coAdmin, image)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/plugins/bookmark/setup/tab");
        }

        Assert.False(await _factory.QueryAsync(db => db.Tabs.AnyAsync(Cancel)));
        (await GetAsync(user, Base + "/setup/tab")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        var created = await GetAsync(coAdmin, Base + "/setup/tab");
        created.AssertSuccess("Tab created");
        var tab = Assert.Single(created.Data.EnumerateArray());
        Assert.Equal(("Bookmarks", "/bookmarks", 0, 1, "fontawesome::book", GroupLevels.User),
            (tab.GetProperty("name").GetString(), tab.GetProperty("url").GetString(), tab.GetProperty("type").GetInt32(),
             tab.GetProperty("enabled").GetInt32(), tab.GetProperty("image").GetString(), tab.GetProperty("group_id").GetInt32()));
        (await GetAsync(coAdmin, Base + "/setup/tab")).AssertSuccess("Tab already exists");

        (await GetAsync(coAdmin, Base + "/setup/category")).AssertSuccess("Category created");
        var again = await GetAsync(coAdmin, Base + "/setup/category");
        again.AssertSuccess("Categories already exists");
        var category = Assert.Single(again.Data.EnumerateArray());
        Assert.Equal(("Unsorted", 1), (category.GetProperty("category").GetString(), category.GetProperty("default").GetInt32()));
    }

    [Theory]
    [InlineData("POST", "/tabs")]
    [InlineData("PUT", "/tabs")]
    [InlineData("PUT", "/tabs/1")]
    [InlineData("DELETE", "/tabs/1")]
    [InlineData("POST", "/categories")]
    [InlineData("DELETE", "/categories/1")]
    public async Task Writes_from_another_site_are_refused(string method, string path)
    {
        await EnablePluginAsync();
        await _factory.UpdateAsync(async db =>
        {
            db.BookmarkCategories.Add(new BookmarkCategory { Id = 1, CategoryId = 1, Name = "Keep", IsDefault = true });
            db.Bookmarks.Add(new Bookmark { Id = 1, Name = "Keep", Url = "https://keep.test", Order = 3, Image = "plex", BackgroundColor = "#000", TextColor = "#fff" });
            await db.SaveChangesAsync(Cancel);
        });
        using var coAdmin = await ClientAsync("csrf-co", GroupLevels.CoAdmin);
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(Base + path, UriKind.Relative))
        {
            Content = JsonContent.Create<object>(path.EndsWith('s') && method == "PUT" ? new[] { new { id = 1, order = 9 } } : Valid("Other")),
        };
        request.Headers.Add("Origin", "https://evil.example");

        (await SendAsync(coAdmin, request)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {Base}{path}");
        Assert.Equal(1, await _factory.QueryAsync(db => db.Bookmarks.CountAsync(Cancel)));
        Assert.Equal(3, (await _factory.QueryAsync(db => db.Bookmarks.SingleAsync(Cancel))).Order);
        Assert.Equal(1, await _factory.QueryAsync(db => db.BookmarkCategories.CountAsync(Cancel)));
    }

    [Fact]
    public async Task The_page_is_html_encoded_filtered_and_only_for_callers_who_can_see_bookmarks()
    {
        await EnablePluginAsync();
        await SeedPageAsync(_factory);
        using var guest = _factory.AnonymousClient();
        using var user = await ClientAsync("page-user", GroupLevels.User);
        var key = await ApiKeyAsync();

        // No Bookmarks tab and no widget: only admins (and the API key) get the page.
        (await GetAsync(guest, Base + "/page")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await GetAsync(user, Base + "/page")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using (var withKey = new HttpRequestMessage(HttpMethod.Get, new Uri(Base + "/page", UriKind.Relative)))
        {
            withKey.Headers.Add("Token", key);
            Assert.Contains("Admin panel", (await SendAsync(guest, withKey)).Data.GetString(), StringComparison.Ordinal);
        }

        // A Bookmarks tab for signed-in users: they get what their group may see.
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Links", Type = TabType.Internal, Url = "api/v2/plugins/bookmark/page", Enabled = true, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        (await GetAsync(guest, Base + "/page")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        using var response = await user.GetAsync(new Uri(Base + "/page", UriKind.Relative), Cancel);
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
        var html = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("response").GetProperty("data").GetString()!;
        AssertPage(html);
    }

    [Fact]
    public async Task The_homepage_widget_also_opens_the_page()
    {
        await EnablePluginAsync();
        await SeedPageAsync(_factory);
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Enabled = true, RequiredGroupId = GroupLevels.AnySignedIn });
            await db.SaveChangesAsync(Cancel);
        });
        using var guest = _factory.AnonymousClient();
        using var user = await ClientAsync("widget-page-user", GroupLevels.User);

        (await GetAsync(guest, Base + "/page")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        AssertPage((await GetAsync(user, Base + "/page")).Data.GetString()!);
    }

    /// <summary>Two categories with something for a User, an empty one, and bookmarks a User mustn't get as links.</summary>
    internal static Task SeedPageAsync(HomePortFactory factory) => factory.UpdateAsync(async db =>
    {
        db.BookmarkCategories.AddRange(
            new BookmarkCategory { CategoryId = 1, Name = "Work <stuff>", Order = 2, IsDefault = true },
            new BookmarkCategory { CategoryId = 2, Name = "Home", Order = 1 },
            new BookmarkCategory { CategoryId = 3, Name = "Empty", Order = 3 });
        db.Bookmarks.AddRange(
            new Bookmark { Name = "<b>Docs</b>", Url = "https://docs.test/?a=1&b=2", CategoryId = 1, Order = 1, GroupId = GroupLevels.User, Image = "dashboard-icons::bookstack", BackgroundColor = "#123456", TextColor = "#fff" },
            new Bookmark { Name = "Admin panel", Url = "https://admin.test", CategoryId = 1, Order = 2, GroupId = GroupLevels.Admin, Image = "plex", BackgroundColor = "#000", TextColor = "#fff" },
            new Bookmark { Name = "Switched off", Url = "https://off.test", CategoryId = 1, Order = 3, Enabled = false, GroupId = GroupLevels.Guest },
            new Bookmark { Name = "Sneaky", Url = "javascript:alert(document.cookie)", CategoryId = 2, Order = 1, GroupId = GroupLevels.Guest, BackgroundColor = "red;background:url(x)" },
            new Bookmark { Name = "Router", Url = "http://192.168.1.1", CategoryId = 2, Order = 2, GroupId = GroupLevels.User, Image = "alphanumeric::RT" },
            new Bookmark { Name = "Empty's only", Url = "https://hidden.test", CategoryId = 3, Order = 1, GroupId = GroupLevels.CoAdmin },
            new Bookmark { Name = "Orphan", Url = "https://orphan.test", CategoryId = 9, Order = 1, GroupId = GroupLevels.Guest });
        await db.SaveChangesAsync(Cancel);
    });

    /// <summary>What a User (group 4) must see of <see cref="SeedPageAsync"/>, wherever it's rendered.</summary>
    internal static void AssertPage(string html)
    {
        Assert.Contains("&lt;b&gt;Docs&lt;/b&gt;", html, StringComparison.Ordinal);
        Assert.Contains("Work &lt;stuff&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://docs.test/?a=1&amp;b=2\" target=\"_blank\" rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
        Assert.Contains("--bm-base:#123456", html, StringComparison.Ordinal);
        Assert.Contains("https://cdn.jsdelivr.net/gh/homarr-labs/dashboard-icons/svg/bookstack.svg", html, StringComparison.Ordinal);
        Assert.Contains(">RT<", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("Router", StringComparison.Ordinal) < html.IndexOf("Docs", StringComparison.Ordinal), "Home comes before Work.");

        // Shown, but never as a link, and its bad colour is replaced.
        Assert.Contains("Sneaky", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(x)", html, StringComparison.Ordinal);

        Assert.DoesNotContain("Admin panel", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Switched off", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Empty", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Orphan", html, StringComparison.Ordinal);
    }

    private async Task<string> ApiKeyAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
    }
}
