using System.Net;
using System.Text.Json;
using HomePort.Data;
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
    public async Task List_shows_visible_tabs_with_url_variables_plus_categories_and_groups()
    {
        var username = Unique("Viewer");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync(username, GroupLevels.CoAdmin));
        var visible = await AddTabAsync(t => t.Url = "https://{domain}/u/{username_lower}?g={group_id}&n={group}");
        var disabled = await AddTabAsync(t => t.Enabled = false);
        var outOfRange = await AddTabAsync(t => t.GroupIdMax = GroupLevels.PowerUser);
        var addedForAdmins = await AddTabAsync(t => (t.GroupIdMax, t.AddToAdmin) = (GroupLevels.PowerUser, true));

        var result = await GetAsync(client, "/api/v2/tabs");

        result.AssertSuccess(null);
        var tabs = result.Data.GetProperty("tabs").EnumerateArray().ToDictionary(t => t.GetProperty("id").GetInt32());
        Assert.Equal($"https://localhost/u/{username.ToLowerInvariant()}?g=1&n=Co-Admin", tabs[visible.Id].GetProperty("url").GetString());
        Assert.False(tabs.ContainsKey(disabled.Id));
        Assert.False(tabs.ContainsKey(outOfRange.Id));
        Assert.True(tabs.ContainsKey(addedForAdmins.Id));
        Assert.Equal([0, 1, 2, 3, 4, 999], result.Data.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("group_id").GetInt32()).Where(id => id is <= 4 or 999));
        Assert.True(result.Data.TryGetProperty("categories", out _));
        (await GetAsync(client, "/api/v2/categories")).AssertSuccess(null);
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

        (await PutAsync(client, $"/api/v2/tabs/{second.Id}", new { name = second.Name, @default = true, type = "2" })).AssertSuccess("Tab info updated");

        var tabs = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Id == first.Id || t.Id == second.Id).ToDictionaryAsync(t => t.Id));
        Assert.False(tabs[first.Id].IsDefault);
        Assert.True(tabs[second.Id].IsDefault);
        Assert.Equal(TabType.NewWindow, tabs[second.Id].Type);
        Assert.Contains(await _factory.AuditAsync("tab.update"), a => a.Detail == $"Tab {second.Id} '{second.Name}': name, default, type");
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
        var highestKey = await _factory.QueryAsync(db => db.Categories.MaxAsync(c => (int?)c.CategoryId)) ?? 0;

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
}
