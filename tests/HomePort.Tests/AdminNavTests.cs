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
    private sealed class FakeTabs : ComponentBase;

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
