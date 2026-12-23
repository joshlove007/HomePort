using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class PortalNavigationTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PortalNavigationTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Tab NewTab(string name, int groupId, TabType type = TabType.Iframe, int categoryId = 0, int order = 1) => new()
    {
        Name = name,
        Url = $"https://{name.ToLowerInvariant().Replace(' ', '-')}.example.test/",
        Type = type,
        Enabled = true,
        GroupId = groupId,
        CategoryId = categoryId,
        Order = order,
    };

    private static Task SeedAsync(HomePortFactory factory, params Tab[] tabs) => factory.UpdateAsync(db =>
    {
        db.Tabs.AddRange(tabs);
        return db.SaveChangesAsync(Ct);
    });

    private static int Count(string html, string value) => Regex.Count(html, Regex.Escape(value));

    [Fact]
    public async Task Signed_out_home_page_hands_guests_to_sign_in_until_a_tab_is_theirs_and_then_offers_one_sign_in_button()
    {
        // A database of its own: the rule depends on there being no guest tabs at all.
        using var factory = new HomePortFactory();
        using var guest = factory.AnonymousClient();
        using var early = await factory.SignedInClientAsync(await factory.AddUserAsync("early", GroupLevels.User));
        var noTabs = await early.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.DoesNotContain("id=\"hp-sidebar\"", noTabs, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-menu-toggle", noTabs, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-launcher-toggle", noTabs, StringComparison.Ordinal);
        await SeedAsync(factory, NewTab("Members Only", GroupLevels.AnySignedIn));

        using var empty = await guest.GetAsync(new Uri("/", UriKind.Relative), Ct);

        // A page, not a 302, so portal.js can still send a #<name> deep link to /tab/<name> before signing in.
        var emptyHtml = await empty.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Contains("no-store", empty.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Contains("data-hp-signin-redirect=\"/signin\"", emptyHtml, StringComparison.Ordinal);
        Assert.Contains("<noscript><meta http-equiv=\"refresh\" content=\"0; url=/signin\" /></noscript>", emptyHtml, StringComparison.Ordinal);
        Assert.Contains("js/portal", emptyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("hp-hero", emptyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-shell", emptyHtml, StringComparison.Ordinal);
        using var member = await factory.SignedInClientAsync(await factory.AddUserAsync("member", GroupLevels.User));
        Assert.Contains("data-hp-tab=\"Members Only\"", await member.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);

        // A guest tab that opens in a new window: the start page (hero) shows, with the header's button only.
        await SeedAsync(factory, NewTab("Guest Docs", GroupLevels.Guest, TabType.NewWindow, order: 2));
        using var hero = await guest.GetAsync(new Uri("/", UriKind.Relative), Ct);
        var heroHtml = await hero.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, hero.StatusCode);
        Assert.Contains("class=\"hp-hero hp-stack\"", heroHtml, StringComparison.Ordinal);
        Assert.Equal(1, Count(heroHtml, "href=\"/signin\""));
        Assert.Contains("class=\"hp-button hp-signin-button\"", heroHtml, StringComparison.Ordinal);

        // A guest tab inside the portal: the shell, still one button.
        await SeedAsync(factory, NewTab("Guest Status", GroupLevels.Guest, order: 3));
        var shellHtml = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("data-hp-initial=\"Guest Status\"", shellHtml, StringComparison.Ordinal);
        Assert.Equal(1, Count(shellHtml, "href=\"/signin\""));
    }

    [Fact]
    public async Task Sign_in_page_has_no_header_sign_in_button()
    {
        using var guest = _factory.AnonymousClient();

        var html = await guest.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);

        Assert.DoesNotContain("hp-signin-button", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, "sidebar")]
    [InlineData("launcher", null, "launcher")]
    [InlineData("launcher", "", "launcher")]
    [InlineData("launcher", "sidebar", "sidebar")]
    [InlineData("sidebar", " Launcher ", "launcher")]
    [InlineData("nonsense", "nonsense", "sidebar")]
    public void Navigation_style_is_the_users_choice_else_the_site_default_else_the_sidebar(string? siteDefault, string? userChoice, string expected) =>
        Assert.Equal(expected, PortalNavigation.Resolve(siteDefault, userChoice));

    [Fact]
    public async Task Guests_get_the_admin_default_and_users_their_own_choice()
    {
        await SeedAsync(_factory, NewTab("Nav Guest Tab", GroupLevels.Guest), NewTab("Nav Member Tab", GroupLevels.User, order: 2));
        var sticksToSidebar = await _factory.AddUserAsync("nav-sidebar", GroupLevels.User);
        var follows = await _factory.AddUserAsync("nav-follows", GroupLevels.User);
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(PortalNavigation.UserSection(sticksToSidebar.Id), new UserPortalSettings { NavigationStyle = "sidebar" }, Ct);
        using var guest = _factory.AnonymousClient();
        using var sidebarUser = await _factory.SignedInClientAsync(sticksToSidebar);
        using var defaultUser = await _factory.SignedInClientAsync(follows);

        var guestBefore = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        await store.SaveAsync(PortalSettings.Section, new PortalSettings { NavigationStyle = "launcher" }, Ct);
        try
        {
            var guestAfter = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
            var sidebarHtml = await sidebarUser.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
            var defaultHtml = await defaultUser.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

            Assert.Contains("data-nav=\"sidebar\"", guestBefore, StringComparison.Ordinal);
            Assert.Contains("id=\"hp-sidebar\"", guestBefore, StringComparison.Ordinal);
            // One or the other: the sidebar and its menu button, or the launcher.
            Assert.Contains("data-hp-menu-toggle", guestBefore, StringComparison.Ordinal);
            Assert.DoesNotContain("data-hp-launcher-toggle", guestBefore, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"hp-launcher\"", guestBefore, StringComparison.Ordinal);
            Assert.Contains("data-nav=\"launcher\"", guestAfter, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"hp-sidebar\"", guestAfter, StringComparison.Ordinal);
            Assert.DoesNotContain("data-hp-menu-toggle", guestAfter, StringComparison.Ordinal);
            Assert.Contains("id=\"hp-launcher\"", guestAfter, StringComparison.Ordinal);
            // Without JavaScript the launcher can't open: the visible tabs are plain links instead.
            var noScript = Between(guestAfter, "<noscript><nav class=\"hp-noscript-nav\"", "</noscript>");
            Assert.Contains("href=\"/tab/Nav%20Guest%20Tab\" data-hp-tab=\"Nav Guest Tab\"", noScript, StringComparison.Ordinal);
            Assert.DoesNotContain("Nav Member Tab", noScript, StringComparison.Ordinal);
            Assert.DoesNotContain("hp-noscript-nav", guestBefore, StringComparison.Ordinal);
            Assert.Contains("data-nav=\"sidebar\"", sidebarHtml, StringComparison.Ordinal);
            Assert.Contains("id=\"hp-sidebar\"", sidebarHtml, StringComparison.Ordinal);
            Assert.Contains("data-nav=\"launcher\"", defaultHtml, StringComparison.Ordinal);
        }
        finally
        {
            await store.SaveAsync(PortalSettings.Section, new PortalSettings(), Ct);
        }
    }

    [Fact]
    public async Task Account_preferences_save_the_users_navigation_choice()
    {
        await SeedAsync(_factory, NewTab("Nav Account Tab", GroupLevels.User));
        var user = await _factory.AddUserAsync("nav-chooser", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);
        var url = new Uri("/account/preferences", UriKind.Relative);
        var page = await client.GetStringAsync(url, Ct);
        Assert.Contains("value=\"\" checked", page, StringComparison.Ordinal);

        using var saved = await SigninFixture.PostFormAsync(client, "203.0.113.7", url, page, "account-navigation", ("NavigationChoice", "launcher"));

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("/account/preferences?saved=navigation", saved.Headers.Location!.PathAndQuery);
        var after = await client.GetStringAsync(new Uri("/account/preferences?saved=navigation", UriKind.Relative), Ct);
        Assert.Contains("value=\"launcher\" checked", after, StringComparison.Ordinal);
        Assert.Contains("data-nav=\"launcher\"", after, StringComparison.Ordinal);
        Assert.Contains("data-nav=\"launcher\"", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Front_door_hides_navigation_and_keeps_the_saved_full_portal_choice()
    {
        using var factory = new HomePortFactory();
        var user = await factory.AddUserAsync("frontdoor-nav", GroupLevels.User);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(PortalNavigation.UserSection(user.Id), new UserPortalSettings { NavigationStyle = "sidebar" }, Ct);
        await store.SaveAsync(PortalSettings.Section, new PortalSettings { Mode = PortalMode.FrontDoor }, Ct);
        using var client = await factory.SignedInClientAsync(user);
        var url = new Uri("/account/preferences", UriKind.Relative);

        var page = await client.GetStringAsync(url, Ct);
        Assert.Matches("<form[^>]*class=\"hp-account-card\"[^>]*hidden", page);
        Assert.Contains("name=\"NavigationChoice\"", page, StringComparison.Ordinal);
        using var stale = await SigninFixture.PostFormAsync(client, "203.0.113.7", url, page, "account-navigation", ("NavigationChoice", "launcher"));
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal("sidebar", (await store.GetAsync<UserPortalSettings>(PortalNavigation.UserSection(user.Id), Ct)).NavigationStyle);
        await store.SaveAsync(PortalSettings.Section, new PortalSettings(), Ct);
        var full = await client.GetStringAsync(url, Ct);
        Assert.DoesNotMatch("<form[^>]*class=\"hp-account-card\" hidden>", full);
        Assert.Contains("value=\"sidebar\" checked", full, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launcher_lists_only_the_callers_tabs_grouped_by_category()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Categories.Add(new Category { CategoryId = 61, Name = "Launcher Media", Order = 1 });
            return db.SaveChangesAsync(Ct);
        });
        await SeedAsync(
            _factory,
            NewTab("Launch Movies", GroupLevels.PowerUser, categoryId: 61, order: 1),
            NewTab("Launch Wiki", GroupLevels.PowerUser, TabType.NewWindow, order: 2),
            NewTab("Launch Admin Only", GroupLevels.CoAdmin, order: 3),
            new Tab { Name = "Launch Off", Url = "https://off.example.test/", Type = TabType.Iframe, Enabled = false, GroupId = GroupLevels.Guest, Order = 4 });
        var powerUser = await _factory.AddUserAsync("launch-power", GroupLevels.PowerUser);
        var coAdminUser = await _factory.AddUserAsync("launch-coadmin", GroupLevels.CoAdmin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        foreach (var id in new[] { powerUser.Id, coAdminUser.Id })
        {
            await store.SaveAsync(PortalNavigation.UserSection(id), new UserPortalSettings { NavigationStyle = PortalNavigation.Launcher }, Ct);
        }

        using var power = await _factory.SignedInClientAsync(powerUser);
        using var coAdmin = await _factory.SignedInClientAsync(coAdminUser);

        var launcher = Launcher(await power.GetStringAsync(new Uri("/", UriKind.Relative), Ct));
        var adminLauncher = Launcher(await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Ct));

        Assert.Contains("<h2 class=\"hp-launcher-heading\">Launcher Media</h2>", launcher, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-launcher-tile\" href=\"/tab/Launch%20Movies\" data-hp-tab=\"Launch Movies\" title=\"Launch Movies\"", launcher, StringComparison.Ordinal);
        Assert.Contains("href=\"https://launch-wiki.example.test/\" target=\"_blank\" rel=\"noopener\" title=\"Launch Wiki\"", launcher, StringComparison.Ordinal);
        Assert.DoesNotContain("Launch Admin Only", launcher, StringComparison.Ordinal);
        Assert.DoesNotContain("Launch Off", launcher, StringComparison.Ordinal);
        Assert.Contains("data-hp-tab=\"Launch Admin Only\"", adminLauncher, StringComparison.Ordinal);
        Assert.True(launcher.IndexOf("Launcher Media", StringComparison.Ordinal) > launcher.IndexOf("Launch Wiki", StringComparison.Ordinal),
            "Unsorted tabs come first by default");
    }

    [Fact]
    public async Task Icons_are_bare_unless_the_admin_picks_subtle_backgrounds()
    {
        await SeedAsync(_factory, NewTab("Tile Tab", GroupLevels.Guest));
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        using var guest = _factory.AnonymousClient();

        var bare = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        await store.SaveAsync(PortalSettings.Section, new PortalSettings { IconBackgrounds = "subtle" }, Ct);
        try
        {
            var subtle = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

            Assert.DoesNotContain("data-icon-tiles", bare, StringComparison.Ordinal);
            Assert.Contains("data-icon-tiles=\"subtle\"", subtle, StringComparison.Ordinal);
        }
        finally
        {
            await store.SaveAsync(PortalSettings.Section, new PortalSettings(), Ct);
        }
    }

    [Fact]
    public async Task Co_admins_get_an_admin_button_in_the_header_and_users_do_not()
    {
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("gear-user", GroupLevels.User));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("gear-coadmin", GroupLevels.CoAdmin));

        var userHtml = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var coAdminHtml = await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.DoesNotContain("aria-label=\"Admin\"", userHtml, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/admin\" class=\"hp-icon-button\" aria-label=\"Admin\"", coAdminHtml, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/admin\">Admin</a>", coAdminHtml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "system")]
    [InlineData("dark", "dark")]
    [InlineData("light", "light")]
    [InlineData("sepia", "system")]
    public async Task Theme_choice_has_three_states_from_the_cookie(string? cookie, string expected)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"theme-{cookie ?? "none"}", GroupLevels.User));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account", UriKind.Relative));
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", $"homeport_theme={cookie}");
        }

        using var response = await client.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Contains($"data-hp-theme-choice=\"{expected}\" aria-pressed=\"true\"", html, StringComparison.Ordinal);
        Assert.Equal(2, Count(html, "aria-pressed=\"false\""));
        if (expected == "system")
        {
            Assert.DoesNotContain("class=\"hp-portal\" data-theme=", html, StringComparison.Ordinal);
            Assert.Contains("<meta name=\"theme-color\" content=\"#0b1220\" media=\"(prefers-color-scheme: dark)\" />", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"class=\"hp-portal\" data-theme=\"{expected}\"", html, StringComparison.Ordinal);
            Assert.Equal(1, Count(html, "name=\"theme-color\""));
        }
    }

    [Fact]
    public async Task Header_names_the_open_tab_for_narrow_screens()
    {
        await SeedAsync(_factory, NewTab("Title Tab", GroupLevels.Guest));
        using var guest = _factory.AnonymousClient();

        var html = await guest.GetStringAsync(new Uri("/tab/title%20tab", UriKind.Relative), Ct);

        Assert.Contains("<span class=\"hp-header-title\" data-hp-header-title>Title Tab</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launcher_gets_a_filter_past_twelve_apps_and_the_header_shows_the_open_apps_logo()
    {
        using var factory = new HomePortFactory();
        await SeedAsync(factory, [.. Enumerable.Range(1, Web.Components.Portal.AppLauncher.FilterFrom).Select(i => NewTab($"Few {i:D2}", GroupLevels.Guest, order: i))]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>()
                .SaveAsync(PortalSettings.Section, new PortalSettings { NavigationStyle = PortalNavigation.Launcher }, Ct);
        }

        using var guest = factory.AnonymousClient();

        var few = await guest.GetStringAsync(new Uri("/tab/Few%2003", UriKind.Relative), Ct);
        await SeedAsync(factory, NewTab("Few 13", GroupLevels.Guest, order: 13));
        var many = await guest.GetStringAsync(new Uri("/tab/Few%2003", UriKind.Relative), Ct);

        Assert.DoesNotContain("data-hp-launcher-filter", few, StringComparison.Ordinal);
        Assert.Contains("<label for=\"hp-launcher-filter\" class=\"hp-visually-hidden\">Filter apps</label>", many, StringComparison.Ordinal);
        Assert.Contains("<input id=\"hp-launcher-filter\" type=\"search\" placeholder=\"Filter apps\"", many, StringComparison.Ordinal);
        Assert.Matches("data-hp-header-icon aria-hidden=\"true\"><span class=\"hp-icon-tile\"><img class=\"hp-icon\"[^>]*></span></span>\\s*<span class=\"hp-header-title\" data-hp-header-title>Few 03</span>", few);
    }

    [Fact]
    public async Task Sidebar_navigation_also_names_the_open_app_with_its_logo_in_the_header()
    {
        await SeedAsync(_factory, NewTab("Sidebar Title", GroupLevels.Guest));
        using var guest = _factory.AnonymousClient();

        var html = await guest.GetStringAsync(new Uri("/tab/Sidebar%20Title", UriKind.Relative), Ct);

        Assert.Contains("data-nav=\"sidebar\"", html, StringComparison.Ordinal);
        Assert.Matches("data-hp-header-icon aria-hidden=\"true\"><span class=\"hp-icon-tile\">.*?</span></span>\\s*<span class=\"hp-header-title\" data-hp-header-title>Sidebar Title</span>", html);
    }

    [Fact]
    public async Task Pages_without_an_open_tab_leave_the_header_logo_slot_empty()
    {
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("icon-account", GroupLevels.User));

        var html = await user.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);

        Assert.Contains("<span class=\"hp-header-app-icon\" data-hp-header-icon aria-hidden=\"true\"></span>", html, StringComparison.Ordinal);
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"Missing {start}");
        return html[from..html.IndexOf(end, from, StringComparison.Ordinal)];
    }

    // The launcher's tiles: everything from the panel's start to the line under the last group.
    private static string Launcher(string html)
    {
        var start = html.IndexOf("id=\"hp-launcher\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "No launcher on the page");
        return html[start..html.IndexOf("data-hp-launcher-empty", start, StringComparison.Ordinal)];
    }
}
