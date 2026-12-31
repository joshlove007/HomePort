using HomePort.Data;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class TabEditorTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public TabEditorTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_tabs_from_the_editor_are_enabled_but_compat_ones_are_not()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();

        Assert.True((await TabRules.NewForEditorAsync(db, Ct)).Enabled);
        Assert.False((await TabRules.NewAsync(db, Ct)).Enabled);
    }

    [Fact]
    public void Each_page_the_editor_offers_is_one_the_portal_shows()
    {
        foreach (var page in HomePortPages.All)
        {
            var tab = new Tab { Name = string.Empty, Type = TabType.Internal };

            HomePortPages.Choose(tab, page);

            Assert.Equal((page.Path, page.Name, page.Icon), (tab.Url, tab.Name, tab.Image));
            Assert.Equal(page, HomePortPages.Of(tab));
            Assert.Null(TabRules.CheckUrls(tab));
            Assert.NotEqual(TabKind.OtherInternal, PortalMenu.KindOf(tab.Type, tab.Url));
            Assert.NotNull(TabIcons.Resolve(page.Icon));
        }
    }

    [Fact]
    public void Another_page_brings_its_own_name_and_icon_but_never_over_chosen_ones()
    {
        var (homepage, bookmarks) = (HomePortPages.All[0], HomePortPages.All[1]);
        var tab = new Tab { Name = string.Empty, Type = TabType.Internal };

        HomePortPages.Choose(tab, homepage);
        HomePortPages.Choose(tab, bookmarks);
        Assert.Equal((bookmarks.Name, bookmarks.Icon), (tab.Name, tab.Image));

        (tab.Name, tab.Image) = ("Our links", "dashboard-icons::plex");
        HomePortPages.Choose(tab, homepage);
        Assert.Equal((homepage.Path, "Our links", "dashboard-icons::plex"), (tab.Url, tab.Name, tab.Image));
    }

    [Fact]
    public void A_new_tab_for_the_admin_page_starts_at_admins_and_a_chosen_group_stays()
    {
        var (homepage, adminPage) = (HomePortPages.All[0], HomePortPages.All.Single(page => page.Kind == TabKind.AdminSettings));
        var tab = new Tab { Name = string.Empty, Type = TabType.Internal };
        var byPage = HomePortPages.Choose(tab, adminPage);
        Assert.True(byPage);
        Assert.Equal(GroupLevels.Admin, tab.GroupId);
        Assert.False(HomePortPages.Choose(tab, homepage, byPage));
        Assert.Equal(GroupLevels.User, tab.GroupId);

        // Admins picked by hand, before the Admin page.
        tab.GroupId = GroupLevels.Admin;
        byPage = HomePortPages.Choose(tab, adminPage);
        Assert.False(byPage);
        HomePortPages.Choose(tab, homepage, byPage);
        Assert.Equal(GroupLevels.Admin, tab.GroupId);

        tab.GroupId = GroupLevels.CoAdmin;
        HomePortPages.Choose(tab, adminPage);
        Assert.Equal(GroupLevels.CoAdmin, tab.GroupId);
        HomePortPages.Choose(tab, homepage);
        Assert.Equal(GroupLevels.CoAdmin, tab.GroupId);

        var saved = new Tab { Id = 7, Name = "Start", Type = TabType.Internal, GroupId = GroupLevels.User };
        HomePortPages.Choose(saved, adminPage);
        Assert.Equal(GroupLevels.User, saved.GroupId);
    }

    [Theory]
    [InlineData(TabType.Internal, "api/v2/page/homepage", null, "/homepage")]
    [InlineData(TabType.Internal, null, "/bookmarks", "/bookmarks")]
    [InlineData(TabType.Internal, null, "http://homepage.example.test", null)]
    [InlineData(TabType.Internal, "/nothing-here", null, null)]
    [InlineData(TabType.Iframe, "/homepage", null, null)]
    public void A_tab_made_elsewhere_shows_as_the_page_it_is(TabType type, string? url, string? local, string? page) =>
        Assert.Equal(page, HomePortPages.Of(new Tab { Name = string.Empty, Type = type, Url = url, LocalUrl = local })?.Path);

    [Fact]
    public async Task Lists_show_who_sees_a_tab_in_words_not_group_numbers()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(
                new Tab { Name = "Signed-in app", Url = "https://a.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.AnySignedIn },
                new Tab { Name = "Open app", Url = "https://b.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.Guest },
                new Tab { Name = "Range app", Url = "https://c.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.User, GroupIdMax = GroupLevels.SuperUser });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("labels-admin", GroupLevels.Admin));

        var tabs = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct);
        var groups = await client.GetStringAsync(new Uri("/admin/groups", UriKind.Relative), Ct);

        Assert.Contains("Anyone signed in", tabs, StringComparison.Ordinal);
        Assert.Contains("Everyone", tabs, StringComparison.Ordinal);
        Assert.Contains("Super Users to Users", tabs, StringComparison.Ordinal);
        // Text and tooltips only: the page's persisted state is base64 and can contain any digits.
        Assert.DoesNotMatch(@">[^<]*\b99[89]\b[^<]*<|title=""[^""]*\b99[89]\b", tabs);
        Assert.DoesNotMatch(@"Group \d", tabs);
        Assert.Contains("Not signed in", groups, StringComparison.Ordinal);
        Assert.DoesNotMatch(@">[^<]*\b99[89]\b[^<]*<", groups);
        Assert.DoesNotContain("Level", groups, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_this_window_mode_shows_as_its_own_value()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Lab app", Url = "https://lab.test", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("lab-admin", GroupLevels.Admin));

        var tabs = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct);

        Assert.Contains("<span class=\"hp-list-col\">This window</span>", tabs, StringComparison.Ordinal);
        Assert.DoesNotContain("experimental", tabs, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(TabType.Iframe, "https://app.test/", null, true, "https://app.test/")]
    [InlineData(TabType.NewWindow, "https://app.test/", null, false, "https://app.test/")]
    [InlineData(TabType.NewWindow, null, "http://192.0.2.4:8080/", false, "http://192.0.2.4:8080/")]
    [InlineData(TabType.Internal, "/homepage", null, true, "/tab/Home%20page")]
    [InlineData(TabType.Internal, "api/v2/plugins/bookmark/page", null, true, "/tab/Home%20page")]
    [InlineData(TabType.Internal, null, "/bookmarks", true, "/tab/Home%20page")]
    [InlineData(TabType.Internal, "/admin", null, false, null)]
    [InlineData(TabType.Internal, "api/v2/page/settings", null, false, null)]
    public void Internal_tabs_open_through_the_portal_and_only_portal_tabs_open_first(TabType type, string? url, string? localUrl, bool inPortal, string? href)
    {
        var tab = new Tab { Name = "Home page", Type = type, Url = url, LocalUrl = localUrl, Enabled = true, GroupId = GroupLevels.User };

        Assert.Equal(inPortal, HomePort.Web.Components.Admin.TabsPage.OpensInPortal(tab));
        Assert.Equal(href, HomePort.Web.Components.Admin.TabsPage.OpenHref(tab, GroupLevels.Admin));
    }

    [Fact]
    public void A_docked_tabs_open_link_tells_the_app_its_outside_its_tab()
    {
        var tab = new Tab { Name = "SHIP", Type = TabType.Iframe, Url = "https://ship.example.test/", Enabled = true };

        var docks = new HomePort.Web.Dock.DockApps { Apps = { [7] = new() { Origin = "https://ship.example.test" } } };

        Assert.Equal("https://ship.example.test/?dock_standalone=1", docks.Outside(HomePort.Web.Components.Admin.TabsPage.OpenHref(tab, GroupLevels.Admin)));
        Assert.Equal("https://ship.example.test/", new HomePort.Web.Dock.DockApps().Outside(HomePort.Web.Components.Admin.TabsPage.OpenHref(tab, GroupLevels.Admin)));
    }

    [Fact]
    public void An_internal_tab_the_caller_cant_open_in_the_portal_has_no_open_link()
    {
        var guestsOnly = new Tab { Name = "Guests", Type = TabType.Internal, Url = "/homepage", Enabled = true, GroupId = GroupLevels.Guest, GroupIdMax = GroupLevels.Guest };
        var off = new Tab { Name = "Off", Type = TabType.Internal, Url = "/homepage", Enabled = false, GroupId = GroupLevels.Guest };

        Assert.Null(HomePort.Web.Components.Admin.TabsPage.OpenHref(guestsOnly, GroupLevels.Admin));
        Assert.Equal("/tab/Guests", HomePort.Web.Components.Admin.TabsPage.OpenHref(
            new Tab { Name = "Guests", Type = TabType.Internal, Url = "/homepage", Enabled = true, GroupId = GroupLevels.Guest, GroupIdMax = GroupLevels.Guest, AddToAdmin = true },
            GroupLevels.Admin));
        Assert.Null(HomePort.Web.Components.Admin.TabsPage.OpenHref(off, GroupLevels.Admin));
    }

    [Fact]
    public void Dashboard_icons_are_found_and_suggested_from_a_tab_name()
    {
        Assert.Equal("sonarr", DashboardIcons.Search("sonarr", 5)[0]);
        Assert.Equal("home-assistant", DashboardIcons.Suggest("Home Assistant"));
        Assert.Equal("home-assistant", DashboardIcons.Suggest("homeassistant"));
        Assert.Null(DashboardIcons.Suggest("no such app at all"));
    }
}
