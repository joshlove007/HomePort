using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Http;

namespace HomePort.Tests;

public sealed class TabRulesTests
{
    private static Tab NewTab(bool enabled = true, int groupId = GroupLevels.User, int groupIdMax = 0, bool addToAdmin = false, string name = "t") =>
        new() { Name = name, Enabled = enabled, GroupId = groupId, GroupIdMax = groupIdMax, AddToAdmin = addToAdmin };

    [Theory]
    // enabled, group_id, group_id_max, add_to_admin, caller, visible
    [InlineData(true, 4, 0, false, 0, true)]
    [InlineData(true, 4, 0, false, 4, true)]
    [InlineData(true, 4, 0, false, 5, false)]
    [InlineData(true, 4, 0, false, 999, false)]
    [InlineData(false, 999, 0, false, 0, false)]
    [InlineData(false, 999, 0, true, 0, false)]
    [InlineData(true, 999, 0, false, 999, true)]
    [InlineData(true, 999, 5, false, 999, true)]
    [InlineData(true, 999, 5, false, 4, false)]
    [InlineData(true, 4, 2, false, 1, false)]
    [InlineData(true, 4, 2, false, 2, true)]
    [InlineData(true, 999, 999, false, 4, false)]
    [InlineData(true, 999, 999, true, 0, true)]
    [InlineData(true, 999, 999, true, 1, true)]
    [InlineData(true, 999, 999, true, 2, false)]
    [InlineData(true, 999, 999, true, 999, true)]
    public void Visibility_follows_the_group_range_and_add_to_admin(bool enabled, int groupId, int groupIdMax, bool addToAdmin, int caller, bool visible) =>
        Assert.Equal(visible, TabVisibility.IsVisible(NewTab(enabled, groupId, groupIdMax, addToAdmin), caller));

    [Fact]
    public void Visible_tabs_come_in_order_without_duplicates()
    {
        Tab[] tabs =
        [
            new() { Id = 3, Name = "c", Enabled = true, GroupId = 4, Order = 2, AddToAdmin = true },
            new() { Id = 1, Name = "a", Enabled = true, GroupId = 4, Order = 1 },
            new() { Id = 2, Name = "b", Enabled = true, GroupId = 999, GroupIdMax = 999, Order = 1, AddToAdmin = true },
        ];

        Assert.Equal(["a", "b", "c"], TabVisibility.Visible(tabs, GroupLevels.Admin).Select(t => t.Name));
    }

    [Fact]
    public void Default_tab_is_the_flagged_one_else_the_first()
    {
        var first = NewTab(name: "first");
        var flagged = NewTab(name: "flagged");
        flagged.IsDefault = true;

        Assert.Same(flagged, TabVisibility.DefaultTab([first, flagged]));
        Assert.Same(first, TabVisibility.DefaultTab([first, NewTab(name: "second")]));
        Assert.Null(TabVisibility.DefaultTab([]));
    }

    [Theory]
    [InlineData("/api/v2/status", true)]
    [InlineData("api/v2/status", true)]
    [InlineData("../API/v2/status", true)]
    [InlineData("/x/../api/v2/status", true)]
    [InlineData("/%61pi/v2/status", true)]
    [InlineData("\\api\\v2", true)]
    [InlineData("https:/api/v2/status", true)]
    [InlineData("https:api/v2/status", true)]
    [InlineData("https://portal.example.test:8443/api/v2/status?x=1", true)]
    [InlineData("HTTPS:\\\\Portal.Example.test:8443\\api\\v2", true)]
    [InlineData("https:////portal.example.test:8443/api", true)]
    [InlineData("//portal.example.test:8443/x/%2e%2e/api/v2", true)]
    [InlineData("https://someone@portal.example.test:8443/api/v2", true)]
    [InlineData("https://home.example.test/api/v2", true)]
    [InlineData("https://portal.example.test:8989/api/v3", false)]
    [InlineData("https://app.example.test/api/docs", false)]
    [InlineData("https://portal.example.test:8443/sonarr/api", false)]
    [InlineData("https://portal.example.test:8443", false)]
    [InlineData("/homepage?next=/api/v2", false)]
    [InlineData("/apis/", false)]
    public void Homeports_own_api_isnt_a_page_for_a_tab(string url, bool own)
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString("portal.example.test", 8443);

        Assert.Equal(own, ReturnUrls.OpensOwnApi(request, "https://home.example.test", url));
    }

    [Theory]
    [InlineData("/api/v2/status", TabRules.ApiMessage)]
    [InlineData("/{username}/../api/v2", TabRules.ApiMessage)]
    [InlineData("https://{username}.example.test/api", null)]
    [InlineData("/sonarr", null)]
    public void An_api_path_isnt_saved_as_a_tab(string url, string? message) =>
        Assert.Equal(message, TabRules.CheckUrls(new Tab { Name = "t", Type = TabType.NewWindow, Url = url })?.Message);

    [Fact]
    public void Url_variables_are_filled_in_from_the_caller()
    {
        var caller = new TabUrlContext("portal.example.test:8443", "Alice", "alice@example.test", "Power User", 3, "k0mga");

        var url = TabUrls.Substitute(
            "https://{domain}/u/{username}/{username_lower}?e={email}&g={group}&gid={group_id}&k={komga}&x={unknown}", caller);

        Assert.Equal("https://portal.example.test:8443/u/Alice/alice?e=alice@example.test&g=Power User&gid=3&k=k0mga&x={unknown}", url);
    }

    [Fact]
    public void Url_variables_are_empty_for_guests()
    {
        var guest = new TabUrlContext("portal.example.test", string.Empty, string.Empty, "Guest", GroupLevels.Guest, string.Empty);

        Assert.Equal("https://portal.example.test/?u=&g=Guest&id=999", TabUrls.Substitute("https://{domain}/?u={username}&g={group}&id={group_id}", guest));
    }

    [Theory]
    [InlineData("https://app.example.test/x", "https://app.example.test/x")]
    [InlineData("HTTP://app.example.test", "HTTP://app.example.test")]
    [InlineData("/relative/path", "/relative/path")]
    [InlineData("app/path?x=a:b", "app/path?x=a:b")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData(" JavaScript:alert(1)", null)]
    [InlineData("data:text/html,hi", null)]
    [InlineData("java\tscript:alert(1)", null)]
    [InlineData("", null)]
    public void Only_http_and_relative_urls_are_used(string url, string? expected) => Assert.Equal(expected, TabUrls.Safe(url));

    [Theory]
    [InlineData("https://app.example.test/x", true)]
    [InlineData(" http://192.168.1.10:8096 ", true)]
    [InlineData("https://{domain}/{username}?g={group}", true)]
    [InlineData("https://{username}.example.test/", true)]
    [InlineData("http://[fe80::1]:8080/", true)]
    [InlineData("https://user:pass@app.example.test/", true)]
    [InlineData("//app.example.test/live", true)]
    [InlineData("/sonarr/", true)]
    [InlineData("plex local", false)]
    [InlineData("plex", false)]
    [InlineData("plex.example.test/web", false)]
    [InlineData("192.168.1.10:8096", false)]
    [InlineData("http://plex local/", false)]
    [InlineData("https://", false)]
    [InlineData("https:plex", false)]
    [InlineData("{domain}/plex", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://bücher.example/", true)]
    [InlineData("https://{username}.bücher.example/", true)]
    [InlineData("https://app-.bücher.example/", false)]
    [InlineData("//app-.bücher.example/", false)]
    [InlineData("/\\app-.bücher.example/", false)]
    public void Only_a_web_address_or_a_site_path_can_be_saved(string url, bool allowed)
    {
        Assert.Equal(allowed, TabUrls.IsAddress(url));
        foreach (var type in new[] { TabType.Iframe, TabType.NewWindow })
        {
            Assert.Equal(allowed, TabRules.CheckUrls(new Tab { Name = "t", Type = type, Url = url }) is null);
            Assert.Equal(allowed, TabRules.CheckUrls(new Tab { Name = "t", Type = type, Url = "https://app.example.test", LocalUrl = url }) is null);
        }
    }

    [Fact]
    public void A_homeport_page_keeps_its_organizr_address() =>
        Assert.Null(TabRules.CheckUrls(new Tab { Name = "Home", Type = TabType.Internal, Url = "api/v2/page/homepage" }));

    [Theory]
    [InlineData("plex", TabIcons.DashboardIconsBase + "plex.svg")]
    [InlineData("dashboard-icons::home-assistant", TabIcons.DashboardIconsBase + "home-assistant.svg")]
    [InlineData("plugins/images/tabs/sonarr.png", TabIcons.DashboardIconsBase + "sonarr.svg")]
    [InlineData("https://img.example.test/a.png", "https://img.example.test/a.png")]
    [InlineData("url::https://img.example.test/b.png", "https://img.example.test/b.png")]
    [InlineData("data/userTabs/my-app.png", "/images/tabs/my-app.png")]
    [InlineData("images/tabs/my-app.webp", "/images/tabs/my-app.webp")]
    [InlineData("data/userTabs/../keys/x.png", TabIcon.FallbackUrl)]
    [InlineData("fontawesome::fab fa-github", TabIcon.FallbackUrl)]
    [InlineData("materialize::mdi mdi-home", TabIcon.FallbackUrl)]
    [InlineData("javascript:alert(1)", TabIcon.FallbackUrl)]
    [InlineData("https://[::1]/x.svg", "https://[::1]/x.svg")]
    [InlineData("http://[fe80::1]:8080/icon.png", "http://[fe80::1]:8080/icon.png")]
    [InlineData("https://img.example.test/a::b.png?set=x::y", "https://img.example.test/a::b.png?set=x::y")]
    [InlineData("ftp://img.example.test/a.png", TabIcon.FallbackUrl)]
    [InlineData("", TabIcon.FallbackUrl)]
    public void Icon_references_resolve_to_image_urls(string reference, string expected) =>
        Assert.Equal(expected, TabIcons.Resolve(reference).Url);

    [Fact]
    public void Alphanumeric_icons_show_their_text() =>
        Assert.Equal(new TabIcon(null, "AB"), TabIcons.Resolve("alphanumeric::AB"));

    [Theory]
    [InlineData(TabType.Internal, "api/v2/page/homepage", TabKind.Homepage)]
    [InlineData(TabType.Internal, "api/v2/page/settings", TabKind.AdminSettings)]
    [InlineData(TabType.Internal, "api/v2/plugins/bookmark/page", TabKind.Bookmarks)]
    [InlineData(TabType.Internal, "api/v2/page/other", TabKind.OtherInternal)]
    [InlineData(TabType.Iframe, "https://x.test", TabKind.Iframe)]
    [InlineData(TabType.NewWindow, "https://x.test", TabKind.NewWindow)]
    [InlineData((TabType)3, "https://x.test", TabKind.NewWindow)]
    public void Tab_types_map_to_what_the_portal_does(TabType type, string url, TabKind kind) =>
        Assert.Equal(kind, PortalMenu.KindOf(type, url));

    [Fact]
    public void Iframe_attributes_come_from_the_settings_and_drop_anything_odd()
    {
        var settings = new PortalSettings { Sandbox = "allow-scripts, allow-forms,\"><script>", IframeAllow = "fullscreen,autoplay" };

        Assert.Equal("allow-scripts allow-forms", settings.SandboxAttribute());
        Assert.Equal("fullscreen; autoplay", settings.AllowAttribute());
        Assert.Null(new PortalSettings { Sandbox = " " }.SandboxAttribute());
    }
}
