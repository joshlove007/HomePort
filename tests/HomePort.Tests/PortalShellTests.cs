using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class PortalShellTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PortalShellTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Tab Iframe(string name, int groupId = GroupLevels.User, int order = 1, int categoryId = 0) => new()
    {
        Name = name,
        Url = $"https://{name.ToLowerInvariant().Replace(' ', '-')}.example.test/?u={{username_lower}}",
        Type = TabType.Iframe,
        Enabled = true,
        GroupId = groupId,
        Order = order,
        CategoryId = categoryId,
    };

    private Task SeedAsync(params Tab[] tabs) => _factory.UpdateAsync(db =>
    {
        db.Tabs.AddRange(tabs);
        return db.SaveChangesAsync(Ct);
    });

    [Fact]
    public async Task A_tab_on_homeports_own_api_isnt_shown_or_opened()
    {
        await SeedAsync(
            new Tab { Name = "Shell Window", Url = "https://{domain}/api/v2/status", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 1 },
            new Tab { Name = "Shell Frame", Url = "/api/v2/status", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Order = 2 });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("Shell-Api", GroupLevels.User));

        using var window = await client.GetAsync(new Uri("/tab/Shell%20Window", UriKind.Relative), Ct);
        using var frame = await client.GetAsync(new Uri("/tab/Shell%20Frame", UriKind.Relative), Ct);

        Assert.Equal((System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.NotFound), (window.StatusCode, frame.StatusCode));
        Assert.DoesNotContain("Shell Window", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_in_user_sees_their_tabs_in_categories_with_variables_filled_in()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Categories.Add(new Category { CategoryId = 41, Name = "Shell Media", Order = 1, Image = "plex" });
            return db.SaveChangesAsync(Ct);
        });
        await SeedAsync(
            Iframe("Shell Movies", order: 1, categoryId: 41),
            Iframe("Shell Admin Only", groupId: GroupLevels.CoAdmin, order: 2),
            new Tab { Name = "Shell Docs", Url = "https://docs.example.test", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 3 },
            new Tab { Name = "Shell Off", Url = "https://off.example.test", Enabled = false, GroupId = GroupLevels.Guest, Order = 4 });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("Shell-Viewer", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/tab/Shell%20Movies", UriKind.Relative), Ct);

        Assert.Contains("Shell Media", html, StringComparison.Ordinal);
        Assert.Contains("data-hp-tab=\"Shell Movies\"", html, StringComparison.Ordinal);
        Assert.Contains("src=\"https://shell-movies.example.test/?u=shell-viewer\"", html, StringComparison.Ordinal);
        Assert.Contains($"sandbox=\"{FramePolicy.Recommended.Sandbox}\" allow=\"{FramePolicy.Recommended.Allow}{FramePolicyShellTests.Deny()}\" referrerpolicy=\"no-referrer\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://docs.example.test\" target=\"_blank\" rel=\"noopener\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Shell Admin Only", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Shell Off", html, StringComparison.Ordinal);
        Assert.Contains("Shell-Viewer", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Account menu for Shell-Viewer\"", html, StringComparison.Ordinal);
        Assert.Contains("action=\"/signout\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/admin\"", html, StringComparison.Ordinal);
        Assert.Contains("js/portal", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Guest_sees_only_guest_tabs()
    {
        await SeedAsync(
            Iframe("Guest Status", groupId: GroupLevels.Guest, order: 1),
            Iframe("Members Wiki", groupId: GroupLevels.AnySignedIn, order: 2));
        using var client = _factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("data-hp-tab=\"Guest Status\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Members Wiki", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/signin\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Default_tab_loads_first_and_the_others_wait_until_opened()
    {
        var first = Iframe("Default First", groupId: GroupLevels.PowerUser, order: 1);
        var flagged = Iframe("Default Flagged", groupId: GroupLevels.PowerUser, order: 2);
        flagged.IsDefault = true;
        await SeedAsync(first, flagged);
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("default-viewer", GroupLevels.PowerUser));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("data-hp-initial=\"Default Flagged\"", html, StringComparison.Ordinal);
        Assert.Contains("data-src=\"https://default-first.example.test/?u=default-viewer\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("src=\"https://default-first", html.Replace("data-src=", "data-x=", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("src=\"https://default-flagged.example.test/?u=default-viewer\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admins_get_the_admin_link_and_add_to_admin_tabs()
    {
        var hidden = Iframe("Admin Extra", groupId: GroupLevels.Guest, order: 1);
        hidden.GroupIdMax = GroupLevels.Guest;
        hidden.AddToAdmin = true;
        await SeedAsync(hidden);
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shell-admin", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("data-hp-tab=\"Admin Extra\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_tab_link_sends_guests_to_sign_in_and_is_not_found_for_users()
    {
        using var guest = _factory.AnonymousClient();
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("lost-user", GroupLevels.User));

        using var guestResponse = await guest.GetAsync(new Uri("/tab/No%20Such%20Tab", UriKind.Relative), Ct);
        using var userResponse = await user.GetAsync(new Uri("/tab/No%20Such%20Tab", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Redirect, guestResponse.StatusCode);
        Assert.Equal("/signin?rd=%2Ftab%2FNo%2520Such%2520Tab", guestResponse.Headers.Location!.PathAndQuery);
        Assert.Equal(HttpStatusCode.NotFound, userResponse.StatusCode);
    }

    [Fact]
    public async Task Theme_cookie_is_rendered_so_the_page_does_not_flash()
    {
        using var client = _factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.Add("Cookie", "homeport_theme=dark");

        using var response = await client.SendAsync(request, Ct);

        Assert.Contains("class=\"hp-portal\" data-theme=\"dark\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static Tab WithCamera(Tab tab)
    {
        tab.IframeSecurity = IframeSecurity.Custom;
        tab.IframeSandbox = "allow-scripts allow-same-origin";
        tab.IframeAllow = "camera microphone";
        return tab;
    }

    [Fact]
    public async Task Shell_lets_iframe_tabs_use_the_allowed_features_and_other_pages_stay_locked()
    {
        await SeedAsync(WithCamera(Iframe("Policy Cam", GroupLevels.Guest, order: 1)), Iframe("Policy Plain", GroupLevels.Guest, order: 2));
        using var client = _factory.AnonymousClient();

        using var shell = await client.GetAsync(new Uri("/tab/Policy%20Cam", UriKind.Relative), Ct);
        using var other = await client.GetAsync(new Uri("/signin", UriKind.Relative), Ct);

        var shellPolicy = shell.Headers.GetValues("Permissions-Policy").Single();
        Assert.Matches("camera=\\(self [^)]*\"https://policy-cam\\.example\\.test\"[^)]*\\)", shellPolicy);
        Assert.Matches("microphone=\\(self [^)]*\"https://policy-cam\\.example\\.test\"[^)]*\\)", shellPolicy);
        Assert.DoesNotContain("policy-plain", shellPolicy, StringComparison.Ordinal);
        Assert.Contains("geolocation=()", shellPolicy, StringComparison.Ordinal);
        Assert.Equal("camera=(), microphone=(), display-capture=(), geolocation=(), payment=(), usb=()", other.Headers.GetValues("Permissions-Policy").Single());
    }

    [Fact]
    public async Task Protocol_relative_iframe_urls_count_as_origins_of_the_page_scheme()
    {
        var tab = WithCamera(Iframe("Relative Cam", GroupLevels.Guest, order: 1));
        tab.Url = "//camera.example.test/live";
        await SeedAsync(tab);
        using var client = _factory.AnonymousClient();

        using var shell = await client.GetAsync(new Uri("/tab/Relative%20Cam", UriKind.Relative), Ct);

        Assert.Matches("camera=\\(self [^)]*\"http://camera\\.example\\.test\"[^)]*\\)", shell.Headers.GetValues("Permissions-Policy").Single());
    }

    [Fact]
    public async Task Shell_lists_every_visible_tab_name_for_hash_links()
    {
        await SeedAsync(
            Iframe("Hash App", GroupLevels.Guest, order: 1),
            new Tab { Name = "Hash-App", Url = "https://hash-app.example.test", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.Guest, Order = 2 });
        using var client = _factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/tab/Hash%20App", UriKind.Relative), Ct);

        var names = Regex.Match(html, "data-hp-names=\"([^\"]*)\"").Groups[1].Value;
        var list = JsonSerializer.Deserialize<string[]>(WebUtility.HtmlDecode(names))!;
        Assert.Contains("Hash App", list);
        Assert.Contains("Hash-App", list);
    }

    [Fact]
    public async Task Uploaded_icons_are_served_and_nothing_else_is()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_factory.DataPath, "images", "tabs"));
        await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "my-app.png"), [0x89, 0x50, 0x4E, 0x47], Ct);
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "notes.txt"), "not an image", Ct);
        using var client = _factory.AnonymousClient();

        using var icon = await client.GetAsync(new Uri("/images/tabs/my-app.png", UriKind.Relative), Ct);
        using var text = await client.GetAsync(new Uri("/images/tabs/notes.txt", UriKind.Relative), Ct);
        using var escape = await client.GetAsync(new Uri("/images/tabs/..%2F..%2Fhomeport.db", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, text.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, escape.StatusCode);
    }

    [Fact]
    public async Task Iframe_panes_come_with_a_loading_state_and_a_failure_panel_and_admins_can_edit_the_tab()
    {
        var tab = Iframe("Pane Sonarr", GroupLevels.User, order: 1);
        await SeedAsync(tab);
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("pane-user", GroupLevels.User));
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("pane-admin", GroupLevels.CoAdmin));

        var userHtml = await user.GetStringAsync(new Uri("/tab/Pane%20Sonarr", UriKind.Relative), Ct);
        var adminHtml = await admin.GetStringAsync(new Uri("/tab/Pane%20Sonarr", UriKind.Relative), Ct);

        var pane = WebUtility.HtmlDecode(Regex.Match(userHtml, "<section class=\"hp-pane\" data-tab=\"Pane Sonarr\".*?</section>", RegexOptions.Singleline).Value);
        Assert.Contains("data-state=\"pending\"", pane, StringComparison.Ordinal);
        // The script that lets app.css cover (and hide) a loading app runs before the panes exist.
        Assert.InRange(userHtml.IndexOf("js/portal-start", StringComparison.Ordinal), 0, userHtml.IndexOf("data-hp-shell", StringComparison.Ordinal));
        Assert.Contains("Opening Pane Sonarr", pane, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-pane-failed\" role=\"alert\"", pane, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"insecure\">Pane Sonarr didn't load here</h2>", pane, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-button\" href=\"https://pane-sonarr.example.test/?u=pane-user\" target=\"_blank\" rel=\"noopener\"", pane, StringComparison.Ordinal);
        Assert.Contains("data-hp-retry", pane, StringComparison.Ordinal);
        // For an app HomePort can't check, a bar portal.js shows over it with the same ways out.
        Assert.Matches("<div class=\"hp-pane-hint\" role=\"status\">\\s*<span data-hp-hint-text=\"unknown\">Not loading\\?</span>\\s*<span data-hp-hint-text=\"dock-trying\">Pane Sonarr didn't connect\\. Trying again…</span>\\s*<span data-hp-hint-text=\"dock\">Pane Sonarr didn't connect\\.</span>\\s*<a href=\"https://pane-sonarr\\.example\\.test/\\?u=pane-user\" target=\"_blank\" rel=\"noopener\" data-hp-pane-newwindow>Open Pane Sonarr in a new window</a>", pane);
        Assert.Contains("data-hp-hint-close aria-label=\"Dismiss\"", pane, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit tab", pane, StringComparison.Ordinal);
        Assert.DoesNotContain("/admin/tabs", userHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin/tabs?edit={tab.Id}\">Edit tab</a>", adminHtml, StringComparison.Ordinal);
        // The header's escape hatch for the open iframe tab.
        Assert.Matches("data-hp-tab-newwindow href=\"https://pane-sonarr\\.example\\.test/\\?u=pane-user\"", userHtml);
    }

    [Fact]
    public async Task Quick_switcher_lists_only_visible_tabs_and_admin_pages_only_for_co_admins()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Categories.Add(new Category { CategoryId = 52, Name = "Switch Media", Order = 1 });
            return db.SaveChangesAsync(Ct);
        });
        await SeedAsync(
            Iframe("Switch Movies", GroupLevels.User, order: 1, categoryId: 52),
            Iframe("Switch Secret", GroupLevels.CoAdmin, order: 2),
            new Tab { Name = "Switch Docs", Url = "https://switch-docs.example.test", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 3 });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("switch-user", GroupLevels.User));
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("switch-admin", GroupLevels.CoAdmin));

        var userSwitcher = Switcher(await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct));
        var adminSwitcher = Switcher(await admin.GetStringAsync(new Uri("/account", UriKind.Relative), Ct));

        Assert.Contains("href=\"/tab/Switch%20Movies\" data-hp-tab=\"Switch Movies\" data-hp-name=\"Switch Movies\" data-hp-detail=\"Switch Media\"", userSwitcher, StringComparison.Ordinal);
        Assert.Contains("href=\"https://switch-docs.example.test\" data-hp-name=\"Switch Docs\" target=\"_blank\" rel=\"noopener\"", userSwitcher, StringComparison.Ordinal);
        Assert.DoesNotContain("Switch Secret", userSwitcher, StringComparison.Ordinal);
        Assert.DoesNotContain("/admin", userSwitcher, StringComparison.Ordinal);
        Assert.Contains("placeholder=\"Search apps\"", userSwitcher, StringComparison.Ordinal);
        Assert.Contains("data-hp-name=\"Switch Secret\"", adminSwitcher, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/tabs\" data-hp-name=\"Tabs\" data-hp-detail=\"Admin · Portal\"", adminSwitcher, StringComparison.Ordinal);
        Assert.Contains("placeholder=\"Search apps and admin pages\"", adminSwitcher, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quick_switcher_has_a_close_button_and_no_single_key_shortcut()
    {
        await SeedAsync(Iframe("Switch Close", GroupLevels.User, order: 1));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("switch-close", GroupLevels.User));

        var html = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var switcher = Switcher(html);

        Assert.Matches("<button type=\"button\" class=\"[^\"]*hp-palette-close\" data-hp-palette-close aria-label=\"Close search\"", switcher);
        // Phones: the switcher fills the screen with Cancel in place of the close button (app.css picks one).
        Assert.Contains("<button type=\"button\" class=\"hp-palette-cancel\" data-hp-palette-close>Cancel</button>", switcher, StringComparison.Ordinal);
        Assert.Contains("aria-keyshortcuts=\"Control+K Meta+K\"", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quick_switcher_exposes_its_expanded_state_and_live_result_count()
    {
        await SeedAsync(Iframe("Switch Accessible", GroupLevels.User, order: 1));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("switch-accessible", GroupLevels.User));

        var html = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Contains("data-hp-palette-open aria-haspopup=\"dialog\" aria-controls=\"hp-palette\" aria-expanded=\"false\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"combobox\" aria-autocomplete=\"list\" aria-expanded=\"false\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"dialog\" aria-modal=\"true\" aria-labelledby=\"hp-palette-label\"", html, StringComparison.Ordinal);
        Assert.Contains("data-hp-no-results=\"No results\" data-hp-one-result=\"1 result\" data-hp-many-results=\"{0} results\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"status\" aria-live=\"polite\" aria-atomic=\"true\" data-hp-palette-count", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("data-hp-palette-count", StringComparison.Ordinal) > html.IndexOf("hp-palette-empty", StringComparison.Ordinal));
        Assert.True(html.IndexOf("data-hp-palette-count", StringComparison.Ordinal) < html.IndexOf("hp-palette-hint", StringComparison.Ordinal));
        Assert.Contains("tabindex=\"-1\" lang=\"und\" href=", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fr-CA,fr;q=0.8,en;q=0.5", "fr", "Aller au contenu", "Rechercher des applications", "Fermer la recherche", "Aucun résultat")]
    [InlineData("en-US,en;q=0.9,fr;q=0.5", "en", "Skip to content", "Search apps", "Close search", "No results")]
    [InlineData("de-DE,xx;q=0.5", "en", "Skip to content", "Search apps", "Close search", "No results")]
    [InlineData("fr;q=0,en;q=0.5", "en", "Skip to content", "Search apps", "Close search", "No results")]
    [InlineData("fr;q=invalid,xx", "en", "Skip to content", "Search apps", "Close search", "No results")]
    public async Task Browser_language_translates_chrome_without_mislabeling_the_English_document(string header, string language, string skip, string search, string close, string noResults)
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab { Name = "Language tab", Url = "https://language.example.test", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.Guest });
            return db.SaveChangesAsync(Ct);
        });
        using var guest = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.TryAddWithoutValidation("Accept-Language", header);

        using var response = await guest.SendAsync(request, Ct);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));

        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Contains($"data-hp-skip{(language == "fr" ? " lang=\"fr\"" : "")}>{skip}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"placeholder=\"{search}\"", html, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"{close}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-hp-no-results=\"{noResults}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-hp-name=\"Language tab\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task French_resources_cover_every_English_key_and_admin_keeps_a_keyboard_skip_link()
    {
        using var factory = new HomePortFactory();
        var english = HomePort.Web.Components.UiText.ForLanguage("en");
        var french = HomePort.Web.Components.UiText.ForLanguage("fr");
        var words = UiWords("en");
        var translated = UiWords("fr");
        Assert.Equal(words.Keys.Order(StringComparer.Ordinal), translated.Keys.Order(StringComparer.Ordinal));
        Assert.All(translated, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Value));
            Assert.Equal(words[entry.Key].Contains("{0}", StringComparison.Ordinal), entry.Value.Contains("{0}", StringComparison.Ordinal));
        });
        Assert.NotEqual(english["SkipToContent"], french["SkipToContent"]);
        Assert.Null(english.NameLanguageAttribute);
        Assert.Equal("und", french.NameLanguageAttribute);
        Assert.Equal("en", english.Language);
        Assert.Equal("fr", french.Language);
        Assert.Null(english.LanguageAttribute);
        Assert.Equal("fr", french.LanguageAttribute);

        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("language-admin", GroupLevels.Admin));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/admin", UriKind.Relative));
        request.Headers.TryAddWithoutValidation("Accept-Language", "fr");
        using var response = await admin.SendAsync(request, Ct);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        var body = html[html.IndexOf("<body", StringComparison.Ordinal)..];
        var skip = body.IndexOf("<a class=\"hp-skip-link hp-admin-skip\" href=\"#hp-admin-main\" data-hp-skip lang=\"fr\">Aller au contenu</a>", StringComparison.Ordinal);
        Assert.True(skip >= 0);
        Assert.DoesNotMatch("<(a|button|input|select|textarea|summary|iframe)[\\s>]", body[..skip]);
        Assert.Contains("id=\"hp-admin-main\" tabindex=\"-1\"", html, StringComparison.Ordinal);
        Assert.Contains("placeholder=\"Rechercher des applications et des pages d’administration\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Menu d’administration\"", html, StringComparison.Ordinal);
        Assert.Contains("title=\"Retour au portail\" lang=\"fr\">", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fr", " lang=\"fr\"", " lang=\"und\"", "Applications", "Menu du compte\u00a0: Header Person", "Compte", "Se déconnecter", "Sombre", "(s’ouvre dans une nouvelle fenêtre)")]
    [InlineData("en", "", "", "Apps", "Account menu for Header Person", "Account", "Sign out", "Dark", "(opens in a new window)")]
    public async Task The_header_and_launcher_follow_the_browser_language_but_names_dont(
        string language, string lang, string nameLang, string apps, string accountMenu, string account, string signOut, string dark, string newWindow)
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            var media = new Category { CategoryId = 71, Name = "Media", Order = 1 };
            var tools = new Category { CategoryId = 72, Name = "Tools", Order = 2 };
            db.Categories.AddRange(media, tools);
            await db.SaveChangesAsync(Ct);
            db.Tabs.Add(new Tab { Name = "Wiki", Url = "https://wiki.example.test", Type = TabType.Iframe, CategoryId = tools.CategoryId, Enabled = true, GroupId = GroupLevels.Guest });
            db.Tabs.Add(new Tab { Name = "Films", Url = "https://films.example.test", Type = TabType.NewWindow, CategoryId = media.CategoryId, Enabled = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Ct);
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>()
                .SaveAsync(PortalSettings.Section, new PortalSettings { NavigationStyle = PortalNavigation.Launcher }, Ct);
        }

        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("Header Person", GroupLevels.User));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        using var response = await client.SendAsync(request, Ct);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));

        Assert.Contains($"class=\"hp-launcher\" role=\"dialog\" aria-label=\"{apps}\"{lang} hidden>", html, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"{accountMenu}\"{lang}", html, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"hp-usermenu-name\"{nameLang}>Header Person</p>", html, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/account\">{account}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"<button type=\"submit\">{signOut}</button>", html, StringComparison.Ordinal);
        Assert.Contains($">{dark}</button>", html, StringComparison.Ordinal);
        Assert.Contains($"aria-label=\"Media\"{nameLang}", html, StringComparison.Ordinal);
        Assert.Contains($"<ul class=\"hp-launcher-grid\"{nameLang}>", html, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"hp-visually-hidden\"{lang}>{newWindow}</span>", html, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> UiWords(string language)
    {
        using var stream = typeof(HomePort.Web.Components.UiText).Assembly.GetManifestResourceStream($"UiText-{language}.json")!;
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    [Fact]
    public async Task Pages_start_with_a_skip_link_and_nothing_takes_focus_on_load()
    {
        await SeedAsync(Iframe("Skip Shell", GroupLevels.User, order: 1));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("skip-shell", GroupLevels.User));

        var html = await user.GetStringAsync(new Uri("/tab/Skip%20Shell", UriKind.Relative), Ct);
        var body = html[html.IndexOf("<body", StringComparison.Ordinal)..];
        var skip = body.IndexOf("<a class=\"hp-skip-link\" href=\"#hp-main\" data-hp-skip>Skip to content</a>", StringComparison.Ordinal);

        Assert.True(skip > 0, "No skip link");
        Assert.DoesNotMatch("<(a|button|input|select|textarea|summary|iframe)[\\s>]", body[..skip]);
        Assert.Contains("<main id=\"hp-main\" class=\"hp-content\" tabindex=\"-1\">", body, StringComparison.Ordinal);
        Assert.DoesNotContain("autofocus", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Iframe_panes_carry_their_tab_id_and_a_card_for_an_app_that_is_not_answering()
    {
        var tab = Iframe("Reach Shell", GroupLevels.User, order: 1);
        await SeedAsync(tab, new Tab { Name = "Reach Docs", Url = "https://reach-docs.example.test", Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Order = 2 });
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("reach-shell", GroupLevels.User));

        var html = WebUtility.HtmlDecode(await user.GetStringAsync(new Uri("/tab/Reach%20Shell", UriKind.Relative), Ct));

        Assert.Contains($"data-tab=\"Reach Shell\" aria-label=\"Reach Shell\" data-tab-id=\"{tab.Id}\" data-state=\"pending\"", html, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"down\" hidden>Reach Shell isn't answering</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"insecure\">Reach Shell didn't load here</h2>", html, StringComparison.Ordinal);
        Assert.Contains("data-hp-show-anyway data-hp-reason=\"down local\"", html, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"homeport\" hidden>Reach Shell opens HomePort, not an app</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"local\" hidden>Is Reach Shell running on this computer?</h2>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_quick_switcher_without_anything_to_switch_to()
    {
        using var factory = new HomePortFactory();
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("switch-nothing", GroupLevels.User));

        var html = await user.GetStringAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.DoesNotContain("id=\"hp-palette\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-palette-open", html, StringComparison.Ordinal);
    }

    // The quick switcher's markup, decoded (Razor writes the middle dot as an entity).
    private static string Switcher(string html)
    {
        var match = Regex.Match(html, "<div id=\"hp-palette\".*?</ul>", RegexOptions.Singleline);
        Assert.True(match.Success, "No quick switcher on the page.");
        Assert.Contains("data-hp-palette-open", html, StringComparison.Ordinal);
        return WebUtility.HtmlDecode(match.Value);
    }

    [Fact]
    public async Task Unsorted_tabs_go_below_the_categories_when_set_to_bottom()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var menuSettings = new PortalSettings { UnsortedTabs = "bottom" };
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(PortalSettings.Section, menuSettings, Ct);
        await _factory.UpdateAsync(db =>
        {
            db.Categories.Add(new Category { CategoryId = 77, Name = "Bottom Cat", Order = 1 });
            return db.SaveChangesAsync(Ct);
        });
        await SeedAsync(Iframe("Bottom Loose", GroupLevels.SuperUser, order: 1), Iframe("Bottom Sorted", GroupLevels.SuperUser, order: 2, categoryId: 77));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("bottom-viewer", GroupLevels.SuperUser));

        try
        {
            var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
            var sidebar = html[html.IndexOf("id=\"hp-sidebar\"", StringComparison.Ordinal)..];

            Assert.True(sidebar.IndexOf("Bottom Sorted", StringComparison.Ordinal) < sidebar.IndexOf("data-hp-tab=\"Bottom Loose\"", StringComparison.Ordinal));
            // The quick switcher lists them in the same order.
            Assert.True(html.IndexOf("data-hp-name=\"Bottom Sorted\"", StringComparison.Ordinal) < html.IndexOf("data-hp-name=\"Bottom Loose\"", StringComparison.Ordinal));
        }
        finally
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(PortalSettings.Section, new PortalSettings(), Ct);
        }
    }
}
