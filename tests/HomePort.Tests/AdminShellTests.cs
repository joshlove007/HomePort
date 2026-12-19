using System.Net;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Layout;
using HomePort.Web.Homepage;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The admin shell: menu arrangement, the Homepage page's widget list, and light/dark on the first paint.</summary>
public sealed class AdminShellTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminShellTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_menu_puts_the_most_used_groups_first_and_homepage_under_portal()
    {
        var groups = AdminNav.Arrange(AdminNav.Items).Select(g => g.Group).ToList();

        Assert.Equal([null, "People", "Portal", "Sign-in & SSO", "Settings"], groups.Take(5));
        Assert.DoesNotContain(AdminNav.HomepageGroup, groups);
        var portal = AdminNav.Arrange(AdminNav.Items).Single(g => g.Group == "Portal").Items.Select(i => i.Href).ToList();
        Assert.Equal(["/admin/tabs", "/admin/categories", HomepagePage.Path], portal.Take(3));
    }

    [Fact]
    public void Every_menu_entry_and_widget_settings_page_has_an_icon() =>
        Assert.All(AdminNav.Items, item => Assert.False(string.IsNullOrEmpty(item.Icon), $"{item.Href} has no icon"));

    [Fact]
    public async Task A_long_tab_list_does_not_grow_the_state_an_admin_page_carries_to_its_live_connection()
    {
        // Admin never shows the launcher, so the tab list mustn't ride along with the header: with real data it pushed
        // the circuit's first message past SignalR's size limit and every admin control stopped responding.
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-state", GroupLevels.Admin));
        var before = PersistedStateLength(await GetHtmlAsync(client, "/admin/tabs"));
        await _factory.UpdateAsync(db =>
        {
            for (var i = 0; i < 60; i++)
            {
                db.Tabs.Add(new Tab
                {
                    Name = $"Shell state app {i} with a fairly long name",
                    Type = TabType.Iframe,
                    Url = $"https://app{i}.example.test/some/long/path/to/the/dashboard",
                    Image = $"https://icons.example.test/app{i}.svg",
                    Enabled = true,
                    GroupId = GroupLevels.Guest,
                });
            }

            return db.SaveChangesAsync(Ct);
        });

        var after = PersistedStateLength(await GetHtmlAsync(client, "/admin/tabs"));

        Assert.True(after - before < 1024, $"Carried-over state grew by {after - before} characters for 60 tabs");
    }

    private static int PersistedStateLength(string html)
    {
        const string Marker = "<!--Blazor-Server-Component-State:";
        var start = html.IndexOf(Marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "No carried-over component state in the page");
        return html.IndexOf("-->", start, StringComparison.Ordinal) - start;
    }

    [Fact]
    public async Task Widget_settings_pages_are_listed_on_the_homepage_page_not_in_the_drawer()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-widgets", GroupLevels.CoAdmin));

        var drawer = Drawer(await GetHtmlAsync(client, "/admin"));
        var homepage = await GetHtmlAsync(client, HomepagePage.Path);

        var widgetPages = AdminNav.HomepageSettings(AdminNav.Items);
        Assert.NotEmpty(widgetPages);
        Assert.Contains($"href=\"{HomepagePage.Path}\"", drawer, StringComparison.Ordinal);
        Assert.All(widgetPages, page =>
        {
            Assert.DoesNotContain($"href=\"{page.Href}\"", drawer, StringComparison.Ordinal);
            Assert.Contains($"href=\"{page.Href}\"", homepage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Co_admins_still_do_not_see_admin_only_pages_in_the_drawer()
    {
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-co", GroupLevels.CoAdmin));
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-admin", GroupLevels.Admin));

        var coAdminDrawer = Drawer(await GetHtmlAsync(coAdmin, "/admin"));
        var adminDrawer = Drawer(await GetHtmlAsync(admin, "/admin"));

        var adminOnly = AdminNav.Items.Where(item => item.MaxLevel == GroupLevels.Admin).ToList();
        Assert.NotEmpty(adminOnly);
        Assert.All(adminOnly, item =>
        {
            Assert.DoesNotContain($"href=\"{item.Href}\"", coAdminDrawer, StringComparison.Ordinal);
            Assert.Contains($"href=\"{item.Href}\"", adminDrawer, StringComparison.Ordinal);
        });
        Assert.Contains("href=\"/admin/users\"", coAdminDrawer, StringComparison.Ordinal);
    }

    [Fact]
    public void A_widget_links_its_settings_page_and_icon_from_the_menu_registration()
    {
        var widgets = _factory.Services.GetRequiredService<HomepageWidgets>();
        var plex = widgets.Find("plex")!;
        var visible = AdminNav.Items.Where(item => item.MaxLevel >= GroupLevels.CoAdmin).ToList();

        var (href, icon) = WidgetSettingsLinks.For(plex, visible);

        Assert.Equal(plex.Attribute.SettingsPage, href);
        Assert.Equal(Assert.Single(AdminNav.Items, i => i.Href == href).Icon, icon);
        Assert.Empty(WidgetSettingsLinks.Unclaimed(visible, widgets.All));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public async Task The_theme_cookie_is_read_while_prerendering(string theme)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-theme-{theme}", GroupLevels.CoAdmin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        request.Headers.Add("Cookie", $"homeport_theme={theme}");

        using var response = await client.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains($"class=\"hp-admin\" data-theme=\"{theme}\"", html, StringComparison.Ordinal);
        var palette = theme == "dark" ? HomePortTheme.Theme.PaletteDark : HomePortTheme.Theme.PaletteLight;
        Assert.Contains($"--mud-palette-background: {palette.Background}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("prefers-color-scheme", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_cookie_the_first_paint_follows_the_system_setting()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-theme-system", GroupLevels.CoAdmin));

        var html = await GetHtmlAsync(client, "/admin");

        Assert.Contains("class=\"hp-admin\">", html, StringComparison.Ordinal);
        Assert.Contains("@media (prefers-color-scheme: dark)", html, StringComparison.Ordinal);
        Assert.Contains($"--mud-palette-background: {HomePortTheme.Theme.PaletteDark.Background}", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_system_dark_first_paint_has_the_colours_admin_lists_use()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-theme-palette", GroupLevels.CoAdmin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        request.Headers.Add("Cookie", "homeport_theme=dark");
        using var response = await client.SendAsync(request, Ct);
        var dark = await response.Content.ReadAsStringAsync(Ct);

        // What MudBlazor writes once it knows the theme is dark; the system-dark first paint must match it.
        var live = System.Text.RegularExpressions.Regex.Matches(dark, @"--mud-palette-([a-z-]+): ([^;]+);")
            .GroupBy(m => m.Groups[1].Value)
            .ToDictionary(g => g.Key, g => g.First().Groups[2].Value.Trim());
        foreach (var name in new[] { "background", "background-gray", "surface", "primary", "primary-rgb", "action-default-hover", "text-primary", "lines-default" })
        {
            Assert.Contains($"--mud-palette-{name}: {live[name]};", HomePortTheme.SystemDarkCss, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_admin_header_has_no_app_launcher_even_for_launcher_users()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Shell Launcher Tab", Url = "https://launcher-tab.example.test/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Order = 1 });
            return db.SaveChangesAsync(Ct);
        });
        var user = await _factory.AddUserAsync("shell-launcher", GroupLevels.CoAdmin);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(
                PortalNavigation.UserSection(user.Id), new UserPortalSettings { NavigationStyle = PortalNavigation.Launcher }, Ct);
        }

        using var client = await _factory.SignedInClientAsync(user);

        Assert.Contains("data-hp-launcher-toggle", await GetHtmlAsync(client, "/"), StringComparison.Ordinal);
        var admin = await GetHtmlAsync(client, "/admin");
        Assert.DoesNotContain("data-hp-launcher-toggle", admin, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"hp-launcher\"", admin, StringComparison.Ordinal);
    }

    private static async Task<string> GetHtmlAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    // The drawer's menu: from the nav element to its end.
    private static string Drawer(string html)
    {
        var start = html.IndexOf("hp-admin-nav", StringComparison.Ordinal);
        Assert.True(start >= 0, "No admin menu in the page");
        var end = html.IndexOf("</nav>", start, StringComparison.Ordinal);
        return html[start..end];
    }
}
