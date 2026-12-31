using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

public sealed class TabsCompatTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public TabsCompatTests(HomePortFactory factory) => _factory = factory;

    private async Task<HttpClient> CoAdminAsync() => await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("co"), GroupLevels.CoAdmin));

    private async Task<Tab> AddTabAsync(Action<Tab>? change = null)
    {
        var tab = new Tab { Name = Unique("tab"), Url = "https://app.example.test", Image = "dashboard-icons::plex", Enabled = true, Order = 100 };
        change?.Invoke(tab);
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync();
        });
        return tab;
    }

    [Theory]
    [InlineData("GET", "/api/v2/tabs")]
    [InlineData("GET", "/api/v2/tabs/1")]
    [InlineData("POST", "/api/v2/tabs")]
    [InlineData("PUT", "/api/v2/tabs")]
    [InlineData("PUT", "/api/v2/tabs/1")]
    [InlineData("DELETE", "/api/v2/tabs/1")]
    [InlineData("GET", "/api/v2/categories")]
    [InlineData("POST", "/api/v2/categories")]
    [InlineData("PUT", "/api/v2/categories")]
    [InlineData("PUT", "/api/v2/categories/1")]
    [InlineData("DELETE", "/api/v2/categories/1")]
    public async Task Every_route_needs_level_1(string method, string path)
    {
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("user"), GroupLevels.User));
        using var guest = _factory.AnonymousClient();

        foreach (var client in new[] { user, guest })
        {
            var result = await SendAsync(client, new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative)) { Content = System.Net.Http.Json.JsonContent.Create(new { name = "x" }) });
            result.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        }
    }

    [Fact]
    public async Task Create_checks_fields_in_order()
    {
        using var client = await CoAdminAsync();
        var taken = await AddTabAsync();

        (await PostAsync(client, "/api/v2/tabs", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "no data was sent");
        (await PostAsync(client, "/api/v2/tabs", new { url = "https://x.test" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab name was not supplied");
        (await PostAsync(client, "/api/v2/tabs", new { name = taken.Name.ToUpperInvariant(), url = "https://x.test", image = "i" }))
            .AssertError(HttpStatusCode.Conflict, $"Tab name: {taken.Name.ToUpperInvariant()} is already taken");
        (await PostAsync(client, "/api/v2/tabs", new { name = new string('n', 51), url = "https://x.test", image = "i" }))
            .AssertError(HttpStatusCode.Conflict, "String is over limit of: 50");
        (await PostAsync(client, "/api/v2/tabs", new { name = Unique("t"), url = "plex local", image = "i" })).AssertError(HttpStatusCode.UnprocessableEntity, TabRules.AddressMessage);
        (await PostAsync(client, "/api/v2/tabs", new { name = Unique("t"), url = "https://app-.bücher.example/", image = "i" })).AssertError(HttpStatusCode.UnprocessableEntity, TabRules.AddressMessage);
        (await PostAsync(client, "/api/v2/tabs", new { name = Unique("t"), url = "https://x.test", url_local = "https://app-.bücher.example/", image = "i" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, TabRules.AddressMessage);
        (await PostAsync(client, "/api/v2/tabs", new { name = Unique("t") })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab url or url_local was not supplied");
        (await PostAsync(client, "/api/v2/tabs", new { name = Unique("t"), url_local = "http://x.lan" })).AssertError(HttpStatusCode.UnprocessableEntity, "Tab image was not supplied");
    }

    [Fact]
    public async Task Create_applies_defaults_and_accepts_loose_booleans()
    {
        using var client = await CoAdminAsync();
        var name = Unique("new");
        await _factory.UpdateAsync(async db =>
        {
            db.Categories.Add(new Category { Name = Unique("cat"), CategoryId = 900, IsDefault = true, Order = 1 });
            await db.SaveChangesAsync();
        });
        var highest = await _factory.QueryAsync(db => db.Tabs.MaxAsync(t => (int?)t.Order)) ?? 0;

        var result = await PostAsync(client, "/api/v2/tabs", new { name = $"  {name} ", url = "https://x.test", image = "dashboard-icons::sonarr", splash = "true", ping = 1, preload = "0", unknown = "ignored" });

        result.AssertSuccess("Tab added");
        Assert.Equal(JsonValueKind.Null, result.Data.ValueKind);
        var tab = await _factory.QueryAsync(db => db.Tabs.SingleAsync(t => t.Name == name));
        Assert.Equal((GroupLevels.User, 900, false, false, TabType.Iframe, highest + 1), (tab.GroupId, tab.CategoryId, tab.Enabled, tab.IsDefault, tab.Type, tab.Order));
        Assert.True(tab.Splash);
        Assert.True(tab.Ping);
        Assert.False(tab.Preload);
        Assert.Equal(IframeSecurity.Recommended, tab.IframeSecurity);
        Assert.Contains(await _factory.AuditAsync("tab.create"), a => a.Detail!.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Get_one_returns_the_raw_row_and_respects_the_tab_level()
    {
        using var client = await CoAdminAsync();
        var tab = await AddTabAsync(t => t.Url = "https://{domain}/{username}");
        var adminOnly = await AddTabAsync(t => t.GroupId = GroupLevels.Admin);

        var result = await GetAsync(client, $"/api/v2/tabs/{tab.Id}");

        result.AssertSuccess(null);
        Assert.Equal("https://{domain}/{username}", result.Data.GetProperty("url").GetString());
        Assert.Equal(1, result.Data.GetProperty("enabled").GetInt32());
        Assert.Equal(0, result.Data.GetProperty("default").GetInt32());
        (await GetAsync(client, "/api/v2/tabs/999999")).AssertError(HttpStatusCode.NotFound, "id not found");
        (await GetAsync(client, $"/api/v2/tabs/{adminOnly.Id}")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task List_returns_every_tab_category_and_group_in_order_with_url_variables()
    {
        var username = Unique("Viewer");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync(username, GroupLevels.CoAdmin));
        var withVariables = await AddTabAsync(t => (t.Url, t.Order) = ("https://{domain}/u/{username_lower}?g={group_id}&n={group}", -3));
        var disabled = await AddTabAsync(t => (t.Enabled, t.Order) = (false, -5));
        var outOfRange = await AddTabAsync(t => (t.GroupId, t.GroupIdMax, t.Order) = (GroupLevels.PowerUser, GroupLevels.PowerUser, -4));
        await _factory.UpdateAsync(async db =>
        {
            db.Categories.AddRange(
                new Category { Name = Unique("second"), CategoryId = 700, Order = -1 },
                new Category { Name = Unique("first"), CategoryId = 701, Order = -2 });
            await db.SaveChangesAsync();
        });

        foreach (var path in new[] { "/api/v2/tabs", "/api/v2/categories" })
        {
            var result = await GetAsync(client, path);

            result.AssertSuccess(null);
            var tabs = result.Data.GetProperty("tabs").EnumerateArray().ToList();
            Assert.Equal(await _factory.QueryAsync(db => db.Tabs.CountAsync()), tabs.Count);
            Assert.Equal([disabled.Id, outOfRange.Id, withVariables.Id], tabs.Take(3).Select(t => t.GetProperty("id").GetInt32()));
            Assert.Equal(0, tabs[0].GetProperty("enabled").GetInt32());
            Assert.Equal($"https://localhost/u/{username.ToLowerInvariant()}?g=1&n=Co-Admin", tabs[2].GetProperty("url").GetString());
            var categories = result.Data.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("category_id").GetInt32()).ToList();
            Assert.Equal(await _factory.QueryAsync(db => db.Categories.CountAsync()), categories.Count);
            Assert.Equal([701, 700], categories.Take(2));
            var groups = result.Data.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("group_id").GetInt32()).ToList();
            Assert.Equal(await _factory.QueryAsync(db => db.Groups.CountAsync()), groups.Count);
            Assert.Equal(groups.Order(), groups);
        }
    }

    [Fact]
    public async Task Update_checks_id_body_name_and_range_and_keeps_one_default()
    {
        using var client = await CoAdminAsync();
        var first = await AddTabAsync(t => t.IsDefault = true);
        var second = await AddTabAsync();

        (await PutAsync(client, "/api/v2/tabs/999999", new { name = "x" })).AssertError(HttpStatusCode.NotFound, "No tab info found");
        (await SendAsync(client, new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/tabs/{second.Id}", UriKind.Relative))))
            .AssertError(HttpStatusCode.UnprocessableEntity, "no data was sent");
        (await PutAsync(client, $"/api/v2/tabs/{second.Id}", new { name = first.Name })).AssertError(HttpStatusCode.Conflict, $"Tab name: {first.Name} is already taken");
        (await PutAsync(client, $"/api/v2/tabs/{second.Id}", new { group_id = 2, group_id_max = 3 }))
            .AssertError(HttpStatusCode.Conflict, "Tab group_id must be greater than or equal to group_id_max");

        (await PutAsync(client, $"/api/v2/tabs/{second.Id}", new { name = second.Name, @default = true, type = "1" })).AssertSuccess("Tab info updated");

        var tabs = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Id == first.Id || t.Id == second.Id).ToDictionaryAsync(t => t.Id));
        Assert.False(tabs[first.Id].IsDefault);
        Assert.True(tabs[second.Id].IsDefault);
        Assert.Equal(TabType.Iframe, tabs[second.Id].Type);
        Assert.Contains(await _factory.AuditAsync("tab.update"), a => a.Detail == $"Tab {second.Id} '{second.Name}': name, default, type");
    }

    [Fact]
    public async Task A_homeport_page_needs_a_web_address_to_become_an_app_tab()
    {
        using var client = await CoAdminAsync();
        var page = await AddTabAsync(t => (t.Type, t.Url) = (TabType.Internal, "api/v2/page/homepage"));
        var old = await AddTabAsync(t => t.Url = "plex local");

        (await PutAsync(client, $"/api/v2/tabs/{page.Id}", new { type = "1" })).AssertError(HttpStatusCode.UnprocessableEntity, TabRules.AddressMessage);
        Assert.Equal(TabType.Internal, await _factory.QueryAsync(db => db.Tabs.Where(t => t.Id == page.Id).Select(t => t.Type).SingleAsync()));
        (await PutAsync(client, $"/api/v2/tabs/{page.Id}", new { type = "1", url = "https://x.test" })).AssertSuccess("Tab info updated");
        // Sending the type a tab already has changes nothing, so an older tab's address isn't held against it.
        (await PutAsync(client, $"/api/v2/tabs/{old.Id}", new { type = "1", enabled = false })).AssertSuccess("Tab info updated");
    }

    [Fact]
    public async Task Only_a_tab_shown_in_the_portal_can_be_the_default()
    {
        // A database of its own: which tab the portal opens first depends on every tab there is.
        using var factory = new HomePortFactory();
        Tab Make(string name, TabType type, int order, bool isDefault = false) =>
            new() { Name = name, Url = $"https://{name}.example.test", Image = "dashboard-icons::plex", Type = type, Enabled = true, GroupId = GroupLevels.Guest, Order = order, IsDefault = isDefault };
        var window = Make("window", TabType.NewWindow, 1);
        var home = Make("home", TabType.Iframe, 2, isDefault: true);
        var next = Make("next", TabType.Iframe, 3);
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(window, home, next);
            await db.SaveChangesAsync();
        });
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("default-tabs", GroupLevels.CoAdmin));

        // A new-window tab asking to be the default keeps the real one.
        (await PostAsync(client, "/api/v2/tabs", new { name = "popup", url = "https://popup.example.test", image = "i", type = "2", @default = 1 })).AssertSuccess("Tab added");
        var defaults = await factory.QueryAsync(db => db.Tabs.Where(t => t.IsDefault).Select(t => t.Name).ToListAsync());
        Assert.Equal(["home"], defaults);
        Assert.Contains("data-hp-initial=\"home\"", await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken), StringComparison.Ordinal);

        // The default tab turned into a new-window one loses the flag; the portal opens the first tab it shows.
        (await PutAsync(client, $"/api/v2/tabs/{home.Id}", new { type = "2" })).AssertSuccess("Tab info updated");
        Assert.Empty(await factory.QueryAsync(db => db.Tabs.Where(t => t.IsDefault).ToListAsync()));
        Assert.Contains("data-hp-initial=\"next\"", await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reorder_persists_and_stops_at_the_first_malformed_element()
    {
        using var client = await CoAdminAsync();
        var a = await AddTabAsync();
        var b = await AddTabAsync();
        var c = await AddTabAsync();

        (await PutAsync(client, "/api/v2/tabs", new[] { new { id = a.Id, order = 3 }, new { id = b.Id, order = 1 } })).AssertSuccess("Tab Order updated");
        (await PutAsync(client, "/api/v2/tabs", new object[] { new { id = c.Id, order = 7 }, new { id = a.Id, order = 9, extra = 1 }, new { id = b.Id, order = 9 } }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "data is malformed");
        (await PutAsync(client, "/api/v2/tabs", new[] { new { id = a.Id, order = 0 } })).AssertError(HttpStatusCode.UnprocessableEntity, "data is malformed");
        (await PutAsync(client, "/api/v2/tabs", Array.Empty<object>())).AssertError(HttpStatusCode.UnprocessableEntity, "data is empty or not in array");
        (await PutAsync(client, "/api/v2/tabs", new { id = a.Id, order = 1 })).AssertError(HttpStatusCode.UnprocessableEntity, "data is empty or not in array");

        var orders = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Id == a.Id || t.Id == b.Id || t.Id == c.Id).ToDictionaryAsync(t => t.Id, t => t.Order));
        Assert.Equal(3, orders[a.Id]);
        Assert.Equal(1, orders[b.Id]);
        Assert.Equal(7, orders[c.Id]);
    }

    [Fact]
    public async Task Delete_answers_204_then_404()
    {
        using var client = await CoAdminAsync();
        var tab = await AddTabAsync();

        (await DeleteAsync(client, $"/api/v2/tabs/{tab.Id}")).AssertSuccess(null, HttpStatusCode.NoContent);
        (await DeleteAsync(client, $"/api/v2/tabs/{tab.Id}")).AssertError(HttpStatusCode.NotFound, "id not found");
        Assert.False(await _factory.QueryAsync(db => db.Tabs.AnyAsync(t => t.Id == tab.Id)));
    }

    [Fact]
    public async Task Cross_site_posts_are_refused_like_a_missing_form_key()
    {
        using var client = await CoAdminAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/tabs", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = Unique("csrf"), ["url"] = "https://x.test", ["image"] = "i" }),
        };
        request.Headers.Add("Origin", "https://evil.example");

        (await SendAsync(client, request)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/tabs");
    }

    [Theory]
    [InlineData("https://localhost")]
    [InlineData("http://localhost:8080")]
    [InlineData("null")]
    public async Task The_origin_must_match_scheme_host_and_port(string origin)
    {
        using var client = await CoAdminAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/tabs", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = Unique("origin"), ["url"] = "https://x.test", ["image"] = "i" }),
        };
        request.Headers.Add("Origin", origin);

        (await SendAsync(client, request)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/tabs");
    }

    [Fact]
    public async Task A_new_category_never_adopts_orphaned_tabs()
    {
        using var client = await CoAdminAsync();
        var orphan = await AddTabAsync(t => t.CategoryId = 90000);
        var name = Unique("Fresh");

        (await PostAsync(client, "/api/v2/categories", new { category = name, image = "i" })).AssertSuccess("Category added");

        var key = await _factory.QueryAsync(db => db.Categories.Where(c => c.Name == name).Select(c => c.CategoryId).SingleAsync());
        Assert.True(key > orphan.CategoryId);
    }

    [Fact]
    public async Task Form_posts_from_the_same_origin_work()
    {
        using var client = await CoAdminAsync();
        var name = Unique("form");
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/tabs", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = name, ["url"] = "https://x.test", ["image"] = "i", ["enabled"] = "true" }),
        };
        request.Headers.Add("Origin", "http://localhost");

        (await SendAsync(client, request)).AssertSuccess("Tab added");
        Assert.True(await _factory.QueryAsync(db => db.Tabs.AnyAsync(t => t.Name == name && t.Enabled)));
    }

    [Fact]
    public async Task Categories_crud_and_reorder()
    {
        using var client = await CoAdminAsync();
        var name = Unique("Media");
        var highestKey = await _factory.QueryAsync(async db => Math.Max(
            await db.Categories.MaxAsync(c => (int?)c.CategoryId) ?? 0,
            await db.Tabs.MaxAsync(t => (int?)t.CategoryId) ?? 0));

        (await PostAsync(client, "/api/v2/categories", new { image = "i" })).AssertError(HttpStatusCode.UnprocessableEntity, "Category name was not supplied");
        (await PostAsync(client, "/api/v2/categories", new { category = name })).AssertError(HttpStatusCode.UnprocessableEntity, "Category image was not supplied");
        (await PostAsync(client, "/api/v2/categories", new { category = name, image = "i", @default = 1 })).AssertSuccess("Category added");
        (await PostAsync(client, "/api/v2/categories", new { category = name, image = "i" })).AssertError(HttpStatusCode.Conflict, $"Category name: {name} is already taken");

        var created = await _factory.QueryAsync(db => db.Categories.SingleAsync(c => c.Name == name));
        Assert.Equal(highestKey + 1, created.CategoryId);
        Assert.True(created.IsDefault);

        (await PutAsync(client, "/api/v2/categories/999999", new { category = "x" })).AssertError(HttpStatusCode.NotFound, "No category info found");
        (await PutAsync(client, $"/api/v2/categories/{created.Id}", new { category = name + "2" })).AssertSuccess("Category info updated");
        (await PutAsync(client, "/api/v2/categories", new[] { new { id = created.Id, order = 42 } })).AssertSuccess("Category Order updated");
        Assert.Equal(42, await _factory.QueryAsync(db => db.Categories.Where(c => c.Id == created.Id).Select(c => c.Order).SingleAsync()));

        (await DeleteAsync(client, $"/api/v2/categories/{created.Id}")).AssertSuccess(null, HttpStatusCode.NoContent);
        (await DeleteAsync(client, $"/api/v2/categories/{created.Id}")).AssertError(HttpStatusCode.NotFound, "id not found");
    }

    [Fact]
    public async Task Names_are_stored_as_typed_and_escaped_only_in_compat_output()
    {
        using var client = await CoAdminAsync();
        var ct = TestContext.Current.CancellationToken;

        (await PostAsync(client, "/api/v2/tabs", new { name = "Media & TV", url = "https://media.example.test", image = "i", enabled = 1 })).AssertSuccess("Tab added");
        (await PostAsync(client, "/api/v2/tabs", new { name = "Media &amp; TV", url = "https://escaped.example.test", image = "i", enabled = 1 })).AssertSuccess("Tab added");

        var stored = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Name.StartsWith("Media &")).ToDictionaryAsync(t => t.Name, t => t.Id));
        Assert.Equal(["Media & TV", "Media &amp; TV"], stored.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Media &amp; TV", (await GetAsync(client, $"/api/v2/tabs/{stored["Media & TV"]}")).Data.GetProperty("name").GetString());
        Assert.Equal("Media &amp;amp; TV", (await GetAsync(client, $"/api/v2/tabs/{stored["Media &amp; TV"]}")).Data.GetProperty("name").GetString());

        var plain = await client.GetStringAsync(new Uri("/tab/" + Uri.EscapeDataString("Media & TV"), UriKind.Relative), ct);
        var literal = await client.GetStringAsync(new Uri("/tab/" + Uri.EscapeDataString("Media &amp; TV"), UriKind.Relative), ct);
        Assert.Contains("data-hp-initial=\"Media &amp; TV\"", plain, StringComparison.Ordinal);
        Assert.Contains("src=\"https://media.example.test\"", plain, StringComparison.Ordinal);
        Assert.Contains("data-hp-initial=\"Media &amp;amp; TV\"", literal, StringComparison.Ordinal);
        Assert.Contains("src=\"https://escaped.example.test\"", literal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reorder_that_fails_saves_neither_orders_nor_audit()
    {
        using var factory = new HomePortFactory();
        var tab = new Tab { Name = "Reorder Me", Url = "https://x.test", Order = 1 };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync();
        });
        var ct = TestContext.Current.CancellationToken;

        await factory.UpdateAsync(async db =>
        {
            // A duplicate name makes the save inside the reorder fail after the order update ran.
            db.Tabs.Add(new Tab { Name = tab.Name, Url = "https://y.test" });
            await Assert.ThrowsAsync<DbUpdateException>(() => Web.Compat.TabsCompatEndpoints.ApplyOrderAsync(
                db, [(tab.Id, 9)], new Web.Auth.CurrentUser(null, "test", GroupLevels.Admin, null), TimeProvider.System, ct));
        });

        Assert.Equal(1, await factory.QueryAsync(db => db.Tabs.Where(t => t.Id == tab.Id).Select(t => t.Order).SingleAsync()));
        Assert.Empty(await factory.AuditAsync("tab.reorder"));
    }
}
