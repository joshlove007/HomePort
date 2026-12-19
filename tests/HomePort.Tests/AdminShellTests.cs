using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Layout;
using HomePort.Web.Homepage;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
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
    public void The_menu_puts_email_with_sign_in_and_the_app_sign_ons_in_one_entry()
    {
        var menu = AdminNav.Arrange(AdminNav.Items).ToList();

        var signIn = menu.Single(g => g.Group == "Sign-in & SSO").Items.Select(i => i.Title);
        Assert.Equal(["Sign-in", "Single sign-on", "App sign-on", "Recovery & sign-up", "Email", "User attributes", "API tokens"], signIn);
        Assert.DoesNotContain(menu.SelectMany(g => g.Items), item => item.Title is "YouTube" or "Plex" or "Jellyfin" or "Seerr");
        // Plugins grow with what's installed; the rest of the menu stays short enough to scan.
        Assert.InRange(menu.Where(g => g.Group != "Plugins").Sum(g => g.Items.Count), 12, 21);
    }

    [Theory]
    [InlineData("/admin/sso/plex", "/admin/sso/apps#plex")]
    [InlineData("/admin/sso/jellyfin", "/admin/sso/apps#jellyfin")]
    [InlineData("/admin/sso/seerr", "/admin/sso/apps#seerr")]
    [InlineData("/admin/youtube", "/admin/homepage#integrations")]
    public async Task Moved_admin_pages_send_old_links_to_their_new_place(string path, string target)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-moved{path.Replace('/', '-')}", GroupLevels.Admin));

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.EndsWith(target, response.Headers.Location?.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_youtube_key_is_an_integrations_card_on_the_homepage_page_for_admins_only()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-youtube-admin", GroupLevels.Admin));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-youtube-co", GroupLevels.CoAdmin));

        Assert.Contains("YouTube Data API key", await GetHtmlAsync(admin, HomepagePage.Path), StringComparison.Ordinal);
        Assert.DoesNotContain("YouTube Data API key", await GetHtmlAsync(coAdmin, HomepagePage.Path), StringComparison.Ordinal);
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
        // A widget's settings link shows once it's on the homepage.
        var widgets = _factory.Services.GetRequiredService<HomepageWidgets>();
        await _factory.UpdateAsync(async db =>
        {
            var have = await db.HomepageItems.Select(item => item.Type).ToListAsync(Ct);
            foreach (var widget in widgets.All.Where(widget => !have.Contains(widget.Type)))
            {
                db.HomepageItems.Add(new HomepageItem { Type = widget.Type, Enabled = true, Order = 500 });
            }

            await db.SaveChangesAsync(Ct);
            await db.HomepageItems.ExecuteUpdateAsync(set => set.SetProperty(item => item.Enabled, true), Ct);
        });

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
    public async Task The_widget_list_keeps_a_settings_slot_on_every_row_and_shows_custom_html_once()
    {
        string[] types = ["welcome", "customhtml01", "customhtml04", "pihole"];
        await _factory.UpdateAsync(async db =>
        {
            var have = await db.HomepageItems.Select(item => item.Type).ToListAsync(Ct);
            foreach (var type in types.Except(have))
            {
                db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = true, Order = 600 });
            }

            await db.SaveChangesAsync(Ct);
            await db.HomepageItems.Where(item => types.Contains(item.Type)).ExecuteUpdateAsync(set => set.SetProperty(item => item.Enabled, true), Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-rows", GroupLevels.CoAdmin));

        var html = await GetHtmlAsync(client, HomepagePage.Path);

        // Welcome has no settings page; its row still has the slot, so its switch lines up with the rest.
        var rows = Regex.Count(html, "hp-widget-list-row");
        Assert.True(rows >= types.Length - 1, $"{rows} rows");
        Assert.Equal(rows, Regex.Count(html, "<div class=\"hp-widget-settings\">"));
        Assert.Single(Regex.Matches(html, "aria-label=\"Custom HTML\""));
        Assert.Single(Regex.Matches(html, "<div class=\"hp-gallery-name\">Custom HTML</div>"));
        Assert.Matches("\\d blocks? shown", html);
        Assert.DoesNotContain("Custom HTML 1", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/homepage/customhtml\"", html, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public async Task Warning_snackbars_have_readable_text_on_their_amber(string theme)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-warning-{theme}", GroupLevels.CoAdmin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        request.Headers.Add("Cookie", $"homeport_theme={theme}");
        using var response = await client.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        // A warning snackbar is a filled warning alert: --mud-palette-warning-text on --mud-palette-warning.
        var palette = theme == "dark" ? HomePortTheme.Theme.PaletteDark : HomePortTheme.Theme.PaletteLight;
        Assert.Contains($"--mud-palette-warning: {palette.Warning};", html, StringComparison.Ordinal);
        Assert.Contains($"--mud-palette-warning-text: {palette.WarningContrastText};", html, StringComparison.Ordinal);
        var contrast = Contrast(palette.WarningContrastText, palette.Warning);
        Assert.True(contrast >= 4.5, $"{palette.WarningContrastText} on {palette.Warning}: {contrast:0.00}");
    }

    private static double Contrast(MudBlazor.Utilities.MudColor a, MudBlazor.Utilities.MudColor b)
    {
        static double Luminance(MudBlazor.Utilities.MudColor color)
        {
            static double Channel(byte value)
            {
                var c = value / 255.0;
                return c <= .03928 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
            }

            return (.2126 * Channel(color.R)) + (.7152 * Channel(color.G)) + (.0722 * Channel(color.B));
        }

        var (first, second) = (Luminance(a), Luminance(b));
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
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
    public async Task Admin_pages_have_the_search_pill_and_a_switcher_over_tabs_and_admin_pages_but_no_gear()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Shell Search Tab", Url = "https://search-tab.example.test/", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Order = 1 });
            return db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-search", GroupLevels.CoAdmin));

        var html = await GetHtmlAsync(client, "/admin/tabs");

        var header = html[html.IndexOf("<header class=\"hp-header\"", StringComparison.Ordinal)..html.IndexOf("</header>", StringComparison.Ordinal)];
        Assert.Contains("class=\"hp-search-pill\" data-hp-palette-open", header, StringComparison.Ordinal);
        Assert.Contains("href=\"/\" class=\"hp-admin-portal-link\"", header, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"hp-icon-button\" aria-label=\"Admin\"", header, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-launcher-toggle", header, StringComparison.Ordinal);

        // The switcher is static markup after the live page, with palette.js: tabs load the portal, admin pages stay live.
        var palette = Regex.Match(html, "<div id=\"hp-palette\".*?</ul>", RegexOptions.Singleline).Value;
        Assert.Matches("<a [^>]*href=\"/tab/Shell%20Search%20Tab\" data-hp-tab=\"Shell Search Tab\"[^>]*data-enhance-nav=\"false\"", palette);
        Assert.Matches("<a [^>]*href=\"/admin/users\" [^>]*data-hp-name=\"Users\"", palette);
        Assert.DoesNotMatch("<a [^>]*href=\"/admin/users\" [^>]*data-enhance-nav", palette);
        Assert.DoesNotContain("href=\"/admin/import\"", palette, StringComparison.Ordinal);
        Assert.Contains("js/palette", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("id=\"hp-palette\"", StringComparison.Ordinal) > html.IndexOf("class=\"hp-admin\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_gate_shows_an_empty_state_without_column_headings_until_an_app_is_added()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-gate-empty", GroupLevels.Admin));
        await _factory.UpdateAsync(async db => await db.GatedApps.ExecuteDeleteAsync(Ct));

        var empty = await GetHtmlAsync(client, "/admin/gate");
        await _factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "app.example.test", BackendUrl = "http://192.0.2.10:8080" });
            await db.SaveChangesAsync(Ct);
        });
        var one = await GetHtmlAsync(client, "/admin/gate");
        await _factory.UpdateAsync(async db => await db.GatedApps.ExecuteDeleteAsync(Ct));

        Assert.Contains("<div class=\"hp-gate-empty\">", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("<thead", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("<div class=\"hp-gate-empty\">", one, StringComparison.Ordinal);
        Assert.Contains("<thead", one, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_help_folds_under_the_description_as_learn_more()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-help", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, "/admin/user-attributes");

        var header = Regex.Match(html, "(?s)<div class=\"hp-page-header\">.*?<div class=\"hp-page-body\">").Value;
        Assert.Matches("(?s)hp-page-description.*?<details class=\"hp-page-more\">\\s*<summary>Learn more</summary>", header);
        Assert.Contains("HomePort never renames an account", header, StringComparison.Ordinal);
        Assert.DoesNotContain("hp-page-help", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/gate")]
    [InlineData("/admin/oidc")]
    [InlineData("/admin/oidc/keycloak")]
    [InlineData("/admin/signin")]
    [InlineData("/admin/email")]
    [InlineData("/admin/security-alerts")]
    [InlineData("/admin/forward-auth")]
    [InlineData("/admin/recovery")]
    [InlineData("/admin/avatars")]
    [InlineData("/admin/audit")]
    [InlineData("/admin/user-attributes")]
    [InlineData("/admin/sso/apps")]
    [InlineData("/admin/plugins/bookmarks")]
    [InlineData("/admin/plugins/speedtest")]
    [InlineData("/admin/homepage/pihole")]
    [InlineData("/admin/homepage/sonarr")]
    [InlineData("/admin/homepage/deluge")]
    [InlineData("/admin/homepage/jellyfin")]
    [InlineData("/admin/homepage/plex")]
    [InlineData("/admin/homepage/unifi")]
    [InlineData("/admin/homepage/calendar")]
    [InlineData("/admin/homepage/rtorrent")]
    [InlineData("/admin/homepage/utorrent")]
    [InlineData("/admin/homepage/jdownloader")]
    [InlineData("/admin/homepage/customhtml")]
    [InlineData("/admin/homepage/donate")]
    [InlineData("/admin/homepage/embylivetv")]
    [InlineData("/admin/homepage/jellystat")]
    [InlineData("/admin/homepage/monitorr")]
    [InlineData("/admin/homepage/prompage")]
    [InlineData("/admin/homepage/trakt")]
    [InlineData("/admin/homepage/weather")]
    [InlineData("/admin/homepage/couchpotato")]
    [InlineData("/admin/homepage/sickrage")]
    [InlineData("/admin/backups")]
    public async Task Settings_pages_use_the_page_template_and_save_only_through_the_unsaved_changes_bar(string path)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-save-{path.Replace('/', '-')}", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, path);

        Assert.Contains("class=\"hp-admin-page", html, StringComparison.Ordinal);
        Assert.Matches("(?s)<div class=\"hp-page-header\">.*?<h1", html);
        // The bar only shows once something changed, and there's no other Save on the page.
        Assert.DoesNotMatch(">\\s*Save\\s*<", html);
    }

    [Fact]
    public async Task A_widget_settings_page_shows_its_switch_and_who_sees_it_under_the_title()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-placement", GroupLevels.CoAdmin));

        var html = await GetHtmlAsync(client, "/admin/homepage/pihole");

        var title = html.IndexOf(">Pi-hole</h1>", StringComparison.Ordinal);
        var strip = html.IndexOf("hp-admin-placement", StringComparison.Ordinal);
        Assert.True(title > 0 && strip > title, "The widget's strip comes after the page title");
        Assert.True(html.IndexOf("hp-admin-breadcrumb", StringComparison.Ordinal) < title);
    }

    [Fact]
    public async Task App_pages_show_real_logos_in_the_menu_and_on_single_sign_on_providers_with_the_generic_icon_otherwise()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-logos", GroupLevels.Admin));

        var apps = await GetHtmlAsync(client, "/admin/sso/apps");
        var oidc = await GetHtmlAsync(client, "/admin/oidc");

        Assert.Contains("dashboard-icons/svg/plex.svg", apps, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/jellyfin.svg", apps, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/seerr.svg", apps, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/keycloak.svg", oidc, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/pocket-id.svg", oidc, StringComparison.Ordinal);
        // The generic OpenID Connect provider has no logo: the portal's generic icon, never a broken image.
        Assert.Contains($"src=\"{TabIcon.FallbackUrl}\"", oidc, StringComparison.Ordinal);
        // Each card is one link, named after its provider; the generic one isn't titled like the page.
        Assert.Matches("(?s)<a class=\"hp-access-provider-name hp-access-provider-link\" href=\"/admin/oidc/synology\">Synology</a>", oidc);
        Assert.Contains(">Other OpenID Connect</a>", oidc, StringComparison.Ordinal);
        Assert.Matches("synology-dsm\\.svg\"[^>]* width=\"32\"", oidc);
        Assert.DoesNotContain(">Edit</", oidc, StringComparison.Ordinal);
        Assert.Equal(TabIcon.Fallback, TabIcons.Logo("no-such-app-logo"));
        Assert.Equal(TabIcon.Fallback, TabIcons.Known(TabIcons.Resolve("dashboard-icons::no-such-app-logo")));
        Assert.Equal(TabIcons.Resolve("dashboard-icons::sonarr"), TabIcons.Known(TabIcons.Resolve("sonarr")));
    }

    [Theory]
    [InlineData(false, "client", true, false, "Off")]
    [InlineData(true, " ", true, false, "Needs a client ID")]
    [InlineData(true, "client", false, false, "Off")]
    [InlineData(true, "client", true, true, "Error")]
    [InlineData(true, "client", true, false, "Ready")]
    public void Provider_cards_say_off_needs_a_client_id_ready_or_error(bool enabled, string clientId, bool ssoOn, bool expired, string word)
    {
        var provider = new HomePort.Web.Auth.Oidc.OidcProviderSettings { Enabled = enabled, ClientId = clientId };

        Assert.Equal(word, HomePort.Web.Components.Admin.Oidc.OidcAdmin.StateOf(provider, ssoOn, expired).Word);
    }

    [Fact]
    public void Every_widget_lands_in_a_gallery_category_and_only_the_general_ones_in_other()
    {
        // On purpose in Other: widgets about no app. Anything else in Other is a new widget nobody sorted.
        string[] general = ["welcome", "bookmarks", "donate", "weather", "youtube", .. Enumerable.Range(1, 8).Select(i => $"customhtml{i:00}")];
        var widgets = _factory.Services.GetRequiredService<HomepageWidgets>().All;

        Assert.All(widgets, widget =>
        {
            var category = WidgetCategories.Of(widget, widget.Type);
            Assert.True(category == WidgetCategories.Other == general.Contains(widget.Type), $"{widget.Type} is in {category}");
        });
        // Download clients are found by what they are, so a new one is a download without being listed.
        Assert.All(widgets.Where(widget => typeof(HomePort.Web.Homepage.Widgets.Downloaders.DownloaderWidget).IsAssignableFrom(widget.Component)),
            widget => Assert.Equal(WidgetCategories.Downloads, WidgetCategories.Of(widget, widget.Type)));
        Assert.Contains(widgets, widget => widget.Type == "rtorrent");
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
