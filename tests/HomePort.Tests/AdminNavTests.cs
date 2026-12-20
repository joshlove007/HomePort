using System.Net;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using Microsoft.AspNetCore.Components;

namespace HomePort.Tests;

public sealed class AdminNavTests
{
    [Fact]
    public void The_admin_home_page_is_in_the_menu()
    {
        var home = Assert.Single(AdminNav.Items, item => item.Href == "/admin");

        Assert.Equal("Overview", home.Title);
        Assert.Equal(GroupLevels.CoAdmin, home.MaxLevel);
    }

    [Fact]
    public void Pages_are_found_by_attribute_and_arranged_top_level_first_then_groups_by_their_lowest_order_without_widget_pages()
    {
        var items = AdminNav.Discover(typeof(AdminNavTests).Assembly);

        var arranged = AdminNav.Arrange(items).Select(g => (g.Group, Titles: string.Join(",", g.Items.Select(i => i.Title)))).ToList();

        Assert.Equal(
            [(null, "Dashboard"), ("Portal", "Tabs,Categories"), ("Settings", "Single sign-on,Users")],
            arranged);
        Assert.DoesNotContain(items, item => item.Title == "Needs an id");
        Assert.Equal(["Widget settings"], AdminNav.HomepageSettings(items).Select(i => i.Title));
        Assert.Equal(GroupLevels.AnySignedIn, items.Single(i => i.Title == "Dashboard").MaxLevel);
    }

    [Fact]
    public void Sub_pages_and_sections_stay_out_of_the_menu_and_follow_their_entry_in_the_switcher()
    {
        var items = AdminNav.Discover(typeof(AdminNavTests).Assembly);

        var menu = AdminNav.Arrange(items).SelectMany(g => g.Items).Select(i => i.Title);
        var deeper = AdminNav.Deeper(items).Select(i => (i.Title, i.Href, i.Parent)).ToList();

        Assert.DoesNotContain("User sessions", menu);
        Assert.DoesNotContain("Archived tabs", menu);
        // In menu order (Tabs before Users); the widget page's Homepage entry isn't among these fake pages, so it's left out.
        Assert.Equal([("Archived tabs", "/fake/tabs#archived", "/fake/tabs"), ("User sessions", "/fake/users/sessions", "/fake/users")], deeper);
        Assert.Equal(GroupLevels.Admin, items.Single(i => i.Title == "Archived tabs").MaxLevel);
        Assert.True(items.Single(i => i.Title == "Archived tabs").IsSection);
        Assert.Equal("/fake/users", AdminNav.MenuEntryFor("/fake/users/sessions", items)?.Href);
        Assert.Equal("/fake/tabs", AdminNav.MenuEntryFor("/fake/tabs", items)?.Href);
        Assert.Equal("/fake/users", AdminNav.MenuEntryFor("/fake/users/42/edit", items)?.Href);
        Assert.Null(AdminNav.MenuEntryFor("/fake/nowhere", items));
    }

    [Fact]
    public async Task The_admin_layout_shows_the_discovered_menu()
    {
        using var factory = new HomePortFactory();
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("menu-admin", GroupLevels.Admin));

        using var response = await client.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("mud-nav-link", html, StringComparison.Ordinal);
        Assert.Contains("Overview", html, StringComparison.Ordinal);
    }

    // Fake pages, only for discovery.
    [Route("/fake/dashboard")]
    [AdminNav("Dashboard", Order = 0)]
    private sealed class FakeDashboard : ComponentBase;

    [Route("/fake/users")]
    [AdminNav("Users", Group = "Settings", Order = 30)]
    private sealed class FakeUsers : ComponentBase;

    [Route("/fake/sso")]
    [AdminNav("Single sign-on", Group = "Settings", Order = 20)]
    private sealed class FakeSso : ComponentBase;

    [Route("/fake/tabs")]
    [AdminNav("Tabs", Group = "Portal", Order = 10)]
    [AdminNavSection("Archived tabs", "/fake/tabs#archived", AdminsOnly = true)]
    private sealed class FakeTabs : ComponentBase;

    [Route("/fake/users/sessions")]
    [AdminNav("User sessions", Group = "Settings", Parent = "/fake/users", Order = 1)]
    private sealed class FakeUserSessions : ComponentBase;

    [Route("/fake/categories")]
    [AdminNav("Categories", Group = "Portal", Order = 11)]
    private sealed class FakeCategories : ComponentBase;

    [Route("/fake/widget")]
    [AdminNav("Widget settings", Group = AdminNav.HomepageGroup, Order = 1)]
    private sealed class FakeWidgetSettings : ComponentBase;

    [Route("/fake/users/{id:int}")]
    [AdminNav("Needs an id")]
    private sealed class FakeUserDetail : ComponentBase;
}
