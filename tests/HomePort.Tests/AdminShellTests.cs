using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using OwnWaters.UI.Theme;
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
    public void The_menu_has_six_groups_most_used_first()
    {
        var menu = AdminNav.Arrange(AdminNav.Items).ToDictionary(g => g.Group ?? "", g => g.Items.Select(i => i.Title).ToList());

        Assert.Equal(["", "People", "Portal", "Sign-in", "Access", "System", "Plugins"], menu.Keys);
        Assert.Equal(["Overview"], menu[""]);
        Assert.Equal(["Users", "Groups", "Profiles"], menu["People"]);
        Assert.Equal(["Tabs", "Homepage", "Portal settings", "Announcements"], menu["Portal"]);
        Assert.Equal(["Sign-in", "Single sign-on", "App sign-on", "Recovery & sign-up"], menu["Sign-in"]);
        Assert.Equal(["Gate", "Forward auth", "API tokens"], menu["Access"]);
        Assert.Equal(["Audit log", "Email", "Security alerts", "Backup & restore"], menu["System"]);
        Assert.Equal(["Plugins"], menu["Plugins"]);
        Assert.DoesNotContain(AdminNav.HomepageGroup, menu.Keys);
    }

    [Fact]
    public void The_menu_stays_short_enough_to_fit_a_laptop_screen()
    {
        var entries = AdminNav.Arrange(AdminNav.Items).Sum(g => g.Items.Count);

        // A page opened less than monthly is a section or a sub-page (breadcrumb, Ctrl K), not another menu entry.
        Assert.InRange(entries, 12, AdminNav.MaxMenuEntries);
        Assert.Equal(20, AdminNav.MaxMenuEntries);
        Assert.DoesNotContain(AdminNav.Arrange(AdminNav.Items).SelectMany(g => g.Items),
            item => item.Title is "YouTube" or "Plex" or "Jellyfin" or "Seerr" or "Categories" or "Chat" or "Directory groups" or "Import from Organizr");
    }

    [Fact]
    public void Sub_pages_and_sections_sit_under_a_menu_entry_of_their_group()
    {
        var menu = AdminNav.Arrange(AdminNav.Items).SelectMany(g => g.Items).ToList();
        var deeper = AdminNav.Items.Where(item => !item.InMenu).ToList();

        Assert.All(deeper, item =>
        {
            var entry = AdminNav.MenuEntryFor(item.Href, AdminNav.Items);
            Assert.NotNull(entry);
            Assert.Contains(entry, menu);
            Assert.Equal(item.Group == AdminNav.HomepageGroup ? "Portal" : item.Group, entry.Group);
        });
        Assert.Equal("/admin/plugins", AdminNav.MenuEntryFor("/admin/plugins/chat", AdminNav.Items)?.Href);
        Assert.Equal("/admin/signin", AdminNav.MenuEntryFor("/admin/signin/directory-groups", AdminNav.Items)?.Href);
        Assert.Equal("/admin/tabs", AdminNav.MenuEntryFor("/admin/categories", AdminNav.Items)?.Href);
        Assert.Equal("/admin/backups", AdminNav.MenuEntryFor("/admin/import", AdminNav.Items)?.Href);
        Assert.Equal("/admin/oidc", AdminNav.MenuEntryFor("/admin/oidc/keycloak", AdminNav.Items)?.Href);
        Assert.Equal("/admin/users", AdminNav.MenuEntryFor("/admin/users/3/sessions", AdminNav.Items)?.Href);
        Assert.Equal("/admin", AdminNav.MenuEntryFor("/admin", AdminNav.Items)?.Href);
    }

    [Theory]
    [InlineData("/admin/plugins/chat", "<li><a [^>]*href=\"/admin/plugins\"[^>]*>Plugins</a></li>\\s*<li aria-current=\"page\">Chat</li>")]
    [InlineData("/admin/homepage/pihole", "<li>Portal</li>\\s*<li><a [^>]*href=\"/admin/homepage\"[^>]*>Homepage</a></li>\\s*<li aria-current=\"page\">Pi-hole</li>")]
    [InlineData("/admin/signin/directory-groups", "<li><a [^>]*href=\"/admin/signin\"[^>]*>Sign-in</a></li>\\s*<li aria-current=\"page\">Directory groups</li>")]
    [InlineData("/admin/oidc/keycloak", "<li>Sign-in</li>\\s*<li><a [^>]*href=\"/admin/oidc\"[^>]*>Single sign-on</a></li>\\s*<li aria-current=\"page\">Keycloak</li>")]
    [InlineData("/admin/import", "<li>System</li>\\s*<li><a [^>]*href=\"/admin/backups\"[^>]*>Backup &amp; restore</a></li>")]
    public async Task Sub_pages_have_the_shared_breadcrumb_above_their_title(string path, string crumbs)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-crumbs{path.Replace('/', '-')}", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, path);

        var nav = Regex.Match(html, "(?s)<nav class=\"hp-admin-breadcrumb\" aria-label=\"Breadcrumb\">.*?</nav>").Value;
        Assert.Matches(crumbs, nav);
        Assert.Single(Regex.Matches(html, "hp-admin-breadcrumb"));
        Assert.True(html.IndexOf("hp-admin-breadcrumb", StringComparison.Ordinal) < html.IndexOf("<h1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, false)]
    public async Task The_single_sign_on_page_leads_to_the_local_account_without_SHIP(int group, bool shown)
    {
        // "Not saved: no Admin could sign in any more" sends people there.
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-local-account-{group}", group));

        var html = await GetHtmlAsync(client, "/admin/oidc");

        Assert.Equal(shown, System.Text.RegularExpressions.Regex.IsMatch(html, "<a [^>]*href=\"/admin/oidc/ship/local-account\"[^>]*>Local account</a>"));
        Assert.Contains("Admin > Single sign-on > Local account", HomePort.Web.Auth.SignInMethods.NoAdminLeft, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/oidc", "Single sign-on · Admin · HomePort")]
    [InlineData("/admin/oidc/keycloak", "Keycloak · Single sign-on · Admin · HomePort")]
    [InlineData("/admin/oidc/ship/setup", "Sign in with SHIP · Admin · HomePort")]
    [InlineData("/admin/connect/ship", "Connect SHIP · Admin · HomePort")]
    public async Task Single_sign_on_pages_say_admin_in_their_title_like_the_other_admin_pages(string path, string title)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-title{path.Replace('/', '-')}", GroupLevels.Admin));

        var html = System.Net.WebUtility.HtmlDecode(await GetHtmlAsync(client, path));

        Assert.Contains($"<title>{title}</title>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Menu_pages_have_no_breadcrumb()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-no-crumbs", GroupLevels.Admin));

        Assert.DoesNotContain("hp-admin-breadcrumb", await GetHtmlAsync(client, "/admin/plugins"), StringComparison.Ordinal);
        Assert.DoesNotContain("hp-admin-breadcrumb", await GetHtmlAsync(client, "/admin/categories"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_styles_are_in_the_static_head_not_the_live_one()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-static-head", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, "/admin");

        // What the live HeadOutlet renders sits after its marker, and is rebuilt (unstyled for a moment) when it starts.
        var style = Regex.Match(html, "href=\"css/admin[^\"]*\\.css\"").Index;
        var live = html.IndexOf("<!--Blazor:", StringComparison.Ordinal);
        Assert.True(style > 0 && live > 0 && style < live, $"admin.css at {style}, live head at {live}");
    }

    [Theory]
    [InlineData("/admin/users")]
    [InlineData("/admin/groups")]
    [InlineData("/admin/audit")]
    public async Task Shared_styles_are_in_the_head_only_so_the_page_doesnt_jump(string path)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-shared" + path.Replace('/', '-'), GroupLevels.Admin));

        var html = await GetHtmlAsync(client, path);

        var head = html.IndexOf("</head>", StringComparison.Ordinal);
        foreach (var name in new[] { "css/admin-access", "css/ship-lists" })
        {
            Assert.InRange(Assert.Single(Regex.Matches(html, $"<link rel=\"stylesheet\" href=\"{name}")).Index, 1, head);
        }
    }

    /// <summary>A preload for another address than the stylesheet's would load the font twice and help nobody.</summary>
    [Theory]
    [InlineData("/admin/users")]
    [InlineData("/account")]
    public async Task The_font_is_asked_for_by_the_address_the_stylesheet_has(string path)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-font" + path.Replace('/', '-'), GroupLevels.Admin));

        var html = await GetHtmlAsync(client, path);

        var preload = Assert.Single(Regex.Matches(html, "<link rel=\"preload\" href=\"([^\"]+)\" as=\"font\" type=\"font/woff2\" crossorigin=\"anonymous\""));
        var styles = Assert.Single(Regex.Matches(html, "<link rel=\"stylesheet\" href=\"([^\"]*OwnWaters\\.UI/ownwaters[^\"]*)\""));
        Assert.True(preload.Index < styles.Index, "the font is asked for before the styles");
        var css = await GetHtmlAsync(client, "/" + styles.Groups[1].Value);
        var font = Regex.Match(css, "font-family: \"Inter\";[^}]*src: url\\(\"([^\"]+)\"\\)").Groups[1].Value;
        var root = new Uri("http://localhost/");
        Assert.Equal(new Uri(new Uri(root, styles.Groups[1].Value), font), new Uri(root, preload.Groups[1].Value));
        using var file = await client.GetAsync(new Uri("/" + preload.Groups[1].Value, UriKind.Relative), Ct);
        Assert.Equal("font/woff2", file.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Folded_groups_are_remembered_and_the_open_pages_group_never_folds()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-folded", GroupLevels.Admin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin/audit", UriKind.Relative));
        // As js/admin-nav.js writes it: encodeURIComponent of the comma-separated names.
        request.Headers.Add("Cookie", "homeport_admin_nav=System%2CPlugins%2CNo%20such%20group");
        using var response = await client.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);
        var drawer = Drawer(html);

        // System holds the open page, so it stays open and has no toggle; Plugins folds; the rest are open toggles.
        Assert.DoesNotContain("aria-controls=\"hp-admin-nav-system\"", drawer, StringComparison.Ordinal);
        Assert.Matches("<div id=\"hp-admin-nav-system\">", drawer);
        Assert.Matches("aria-expanded=\"false\" aria-controls=\"hp-admin-nav-plugins\"", drawer);
        Assert.Matches("<div id=\"hp-admin-nav-plugins\" hidden", drawer);
        Assert.Matches("aria-expanded=\"true\" aria-controls=\"hp-admin-nav-people\"", drawer);
        Assert.Equal(["Plugins", "System"], AdminLayout.ParseFolded("System,Plugins,Nope", ["People", "System", "Plugins"]).Order());
    }

    [Fact]
    public async Task A_sub_page_keeps_its_menu_entry_highlighted()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-highlight", GroupLevels.Admin));

        var drawer = Drawer(await GetHtmlAsync(client, "/admin/import"));

        Assert.Matches("<div class=\"mud-nav-item hp-admin-nav-current\"><a href=\"/admin/backups\"", drawer);
    }

    [Theory]
    [InlineData("/admin/sso/plex", "/admin/sso/apps#plex")]
    [InlineData("/admin/avatars", "/admin/profiles#pictures")]
    [InlineData("/admin/user-attributes", "/admin/profiles#attributes")]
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

        var adminOnly = AdminNav.Arrange(AdminNav.Items).SelectMany(g => g.Items).Where(item => item.MaxLevel == GroupLevels.Admin).ToList();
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
        var palette = theme == "dark" ? OwnWatersTheme.Theme.PaletteDark : OwnWatersTheme.Theme.PaletteLight;
        Assert.Contains($"--mud-palette-background: {palette.Background}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("prefers-color-scheme", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public async Task Filled_primary_and_status_colours_have_readable_text_from_the_shared_tokens(string theme)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"shell-fills-{theme}", GroupLevels.CoAdmin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        request.Headers.Add("Cookie", $"homeport_theme={theme}");
        using var response = await client.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);

        // docs/branding/tokens.md: primary and the four status colours, white on a fill in light and navy in dark.
        var palette = theme == "dark" ? OwnWatersTheme.Theme.PaletteDark : OwnWatersTheme.Theme.PaletteLight;
        var (primary, onFill) = theme == "dark" ? ("#60a5fa", "#0f172a") : ("#1d4ed8", "#ffffff");
        Assert.Equal(primary, palette.Primary.ToString(MudBlazor.Utilities.MudColorOutputFormats.Hex));
        foreach (var (name, fill, text) in new[]
                 {
                     ("primary", palette.Primary, palette.PrimaryContrastText),
                     ("success", palette.Success, palette.SuccessContrastText),
                     ("warning", palette.Warning, palette.WarningContrastText),
                     ("error", palette.Error, palette.ErrorContrastText),
                     ("info", palette.Info, palette.InfoContrastText),
                 })
        {
            Assert.Equal(onFill, text.ToString(MudBlazor.Utilities.MudColorOutputFormats.Hex));
            Assert.Contains($"--mud-palette-{name}: {fill};", html, StringComparison.Ordinal);
            Assert.Contains($"--mud-palette-{name}-text: {text};", html, StringComparison.Ordinal);
            var contrast = Contrast(text, fill);
            Assert.True(contrast >= 4.5, $"{name}: {text} on {fill}: {contrast:0.00}");
        }
    }

    [Fact]
    public async Task The_admin_font_stack_reaches_the_browser_with_one_set_of_quotes()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-fonts", GroupLevels.CoAdmin));

        var html = await GetHtmlAsync(client, "/admin");

        // MudBlazor quotes names with a space; quoting them in the theme too made '"Segoe UI"', which matches no font.
        Assert.Contains("--mud-typography-default-family: Inter, 'Segoe UI Variable Text', 'Segoe UI', system-ui", html, StringComparison.Ordinal);
        Assert.DoesNotContain("'\"", html, StringComparison.Ordinal);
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
        Assert.Contains($"--mud-palette-background: {OwnWatersTheme.Theme.PaletteDark.Background}", html, StringComparison.Ordinal);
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
        foreach (var name in new[] { "background", "background-gray", "surface", "primary", "primary-rgb", "primary-text", "error", "error-text", "warning-darken", "action-default-hover", "text-primary", "lines-default", "lines-inputs" })
        {
            Assert.Contains($"--mud-palette-{name}: {live[name]};", OwnWatersTheme.SystemDarkCss, StringComparison.Ordinal);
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
        // Sub-pages and sections are in it too, but wait for a query (data-hp-deeper), and only those the caller may open.
        Assert.Matches("<a [^>]*href=\"/admin/plugins/chat\" [^>]*data-hp-name=\"Chat\" data-hp-detail=\"Admin &#xB7; Plugins\"[^>]*data-hp-deeper", palette);
        Assert.Matches("<a [^>]*href=\"/admin/categories\" [^>]*data-hp-detail=\"Admin &#xB7; Tabs\"[^>]*data-hp-deeper", palette);
        Assert.Matches("<a [^>]*href=\"/admin/homepage/pihole\" [^>]*data-hp-detail=\"Admin &#xB7; Homepage\"", palette);
        Assert.Contains("href=\"/admin/profiles#pictures\"", palette, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/profiles#attributes\"", palette, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/signin/directory-groups\"", palette, StringComparison.Ordinal);
        Assert.DoesNotMatch("<a [^>]*href=\"/admin/users\" [^>]*data-hp-deeper", palette);
        Assert.Contains("js/palette", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("id=\"hp-palette\"", StringComparison.Ordinal) > html.IndexOf("class=\"hp-admin\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ctrl_k_finds_every_admin_page_an_admin_may_open_including_sub_pages_and_sections()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-search-admin", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, "/admin");

        var palette = Regex.Match(html, "<div id=\"hp-palette\".*?</ul>", RegexOptions.Singleline).Value;
        Assert.All(AdminNav.Items, item => Assert.Contains($"href=\"{item.Href}\"", palette, StringComparison.Ordinal));
        Assert.Matches("<a [^>]*href=\"/admin/signin/directory-groups\" [^>]*data-hp-name=\"Directory groups\" data-hp-detail=\"Admin &#xB7; Sign-in\"", palette);
        Assert.Matches("<a [^>]*href=\"/admin/import\" [^>]*data-hp-detail=\"Admin &#xB7; Backup &amp; restore\"", palette);
        Assert.Contains("href=\"/admin/profiles#attributes\"", palette, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_k_reaches_each_portal_settings_card_by_its_fragment()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-portal-cards-admin", GroupLevels.Admin));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-portal-cards-co", GroupLevels.CoAdmin));

        var page = await GetHtmlAsync(admin, "/admin/portal");
        var coAdminPalette = Regex.Match(await GetHtmlAsync(coAdmin, "/admin/portal"), "<div id=\"hp-palette\".*?</ul>", RegexOptions.Singleline).Value;

        var sections = AdminNav.Items.Where(item => item.IsSection && item.Parent == "/admin/portal").ToList();
        Assert.Equal(["Full portal or front door only", "Installable app", "Navigation", "Showing apps inside HomePort"], sections.Select(s => s.Title).Order());
        Assert.All(sections, section =>
        {
            Assert.StartsWith("/admin/portal#", section.Href, StringComparison.Ordinal);
            Assert.Contains($"id=\"{section.Href.Split('#')[1]}\"", page, StringComparison.Ordinal);
        });
        Assert.Equal(GroupLevels.Admin, sections.Single(s => s.Title == "Installable app").MaxLevel);
        Assert.Contains("href=\"/admin/portal#navigation\"", coAdminPalette, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/portal#showing-apps\"", coAdminPalette, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin/portal#installable-app\"", coAdminPalette, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_k_reaches_each_app_sign_on_card_by_its_fragment()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-app-signon-cards", GroupLevels.Admin));

        var page = await GetHtmlAsync(admin, "/admin/sso/apps");

        var sections = AdminNav.Items.Where(item => item.IsSection && item.Parent == "/admin/sso/apps").ToList();
        Assert.Equal(["Jellyfin sign-on", "Plex sign-on", "Seerr sign-on"], sections.Select(s => s.Title).Order());
        Assert.All(sections, section => Assert.Contains($"id=\"{section.Href.Split('#')[1]}\"", page, StringComparison.Ordinal));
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

        var html = await GetHtmlAsync(client, "/admin/profiles");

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
    [InlineData("/admin/profiles")]
    [InlineData("/admin/portal")]
    [InlineData("/admin/plugins/chat")]
    [InlineData("/admin/plugins/invites")]
    [InlineData("/admin/plugins/healthchecks")]
    [InlineData("/admin/plugins/shuckstop")]
    [InlineData("/admin/audit")]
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
    public async Task Password_reset_by_email_shows_off_until_email_is_set_up()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-recovery", GroupLevels.Admin));

        var html = await GetHtmlAsync(client, "/admin/recovery");

        Assert.Contains("Off until email is set up.", html, StringComparison.Ordinal);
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
        // A provider nobody set up says what it needs, with a way to set it up.
        Assert.Contains("Needs a tenant ID and a client ID.", oidc, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Set up Keycloak\"", oidc, StringComparison.Ordinal);
        Assert.Equal(TabIcon.Fallback, TabIcons.Logo("no-such-app-logo"));
        Assert.Equal(TabIcon.Fallback, TabIcons.Known(TabIcons.Resolve("dashboard-icons::no-such-app-logo")));
        Assert.Equal(TabIcons.Resolve("dashboard-icons::sonarr"), TabIcons.Known(TabIcons.Resolve("sonarr")));
    }

    [Theory]
    [InlineData("keycloak", false, null, null, true, false, "Off", "Needs a discovery URL and a client ID.")]
    [InlineData("entra", false, null, null, true, false, "Off", "Needs a tenant ID and a client ID.")]
    [InlineData("google", false, null, " ", true, false, "Off", "Needs a client ID.")]
    [InlineData("google", false, null, "client", true, false, "Off", "set up, turned off")]
    [InlineData("keycloak", true, "https://id.example.test/.well-known/openid-configuration", " ", true, false, "Needs setup", "Needs a client ID.")]
    [InlineData("keycloak", true, null, "client", true, false, "Needs setup", "Needs a discovery URL.")]
    [InlineData("google", true, null, "client", false, false, "Off", "single sign-on is paused")]
    [InlineData("google", true, null, "client", true, true, "Problem", "its secret or certificate has expired")]
    [InlineData("google", true, null, "client", true, false, "OK", null)]
    [InlineData("google", true, null, "client", true, false, null, null, false)]
    public void Provider_cards_say_what_they_need_and_whether_they_are_ready(
        string presetId, bool enabled, string? discoveryUrl, string? clientId, bool ssoOn, bool expired, string? word, string? detail, bool tried = true)
    {
        var provider = new HomePort.Web.Auth.Oidc.OidcProviderSettings { Enabled = enabled, DiscoveryUrl = discoveryUrl ?? string.Empty, ClientId = clientId ?? string.Empty };
        var preset = HomePort.Web.Auth.Oidc.OidcPresets.Find(presetId)!;

        var state = HomePort.Web.Components.Admin.Oidc.OidcAdmin.StateOf(preset, provider, ssoOn, expired, tried);

        // What a provider still needs is on a line of its own; anything else follows the status.
        Assert.Equal((word, detail), (state.Word, state.Detail ?? state.Needs));
    }

    [Fact]
    public void Every_widget_lands_in_a_gallery_category_and_only_the_general_ones_in_other()
    {
        // On purpose in Other: widgets about no app. Anything else in Other is a new widget nobody sorted.
        string[] general = ["welcome", "bookmarks", "donate", "weather", "youtube", "rss", .. Enumerable.Range(1, 8).Select(i => $"customhtml{i:00}")];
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
