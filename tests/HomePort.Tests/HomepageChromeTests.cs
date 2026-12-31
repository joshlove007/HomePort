using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Bookmarks;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The homepage's shared card chrome, the "needs setup" strip, page header and status colours.</summary>
public sealed partial class HomepageChromeTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly Uri Home = new("/", UriKind.Relative);

    [Fact]
    public async Task Widgets_switched_on_but_not_set_up_are_one_strip_for_co_admins_and_hidden_from_everyone_else()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestArtWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Enabled = true, Order = 2, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        var adminUser = await factory.AddUserAsync("ghost-admin", GroupLevels.Admin);
        using var admin = await factory.SignedInClientAsync(adminUser);
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("ghost-coadmin", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("ghost-user", GroupLevels.User));
        using var guest = factory.AnonymousClient();

        var keys = new List<string>();
        foreach (var client in new[] { admin, coAdmin })
        {
            var page = await client.GetStringAsync(Home, Cancel);
            var strip = Strip(page);
            // Hidden until homepage.js has checked it wasn't dismissed for this same list.
            Assert.Matches("<aside class=\"hp-setup-strip\"[^>]* data-hp-setup=\"bookmarks,test-art\"[^>]* hidden>", strip);
            Assert.Contains("2 widgets need setup:", strip, StringComparison.Ordinal);
            Assert.Contains($"<a href=\"{HomepageCards.AdminPage}\" title=\"Test art isn&#x27;t set up yet.\" data-hp-ghost=\"test-art\">Test art</a>", strip, StringComparison.Ordinal);
            Assert.Contains($"<a href=\"{BookmarksAdminPage.Route}\" title=\"The Bookmarks plugin is switched off.\" data-hp-ghost=\"bookmarks\">Bookmarks</a>", strip, StringComparison.Ordinal);
            Assert.Contains($"<a class=\"hp-setup-link\" href=\"{HomepageCards.AdminPage}\">Homepage settings</a>", strip, StringComparison.Ordinal);
            Assert.Contains("data-hp-setup-dismiss aria-label=\"Hide until another widget needs setup\"", strip, StringComparison.Ordinal);
            keys.Add(Regex.Match(strip, "data-hp-store=\"([0-9a-f]{16})\"").Groups[1].Value);

            // No card per widget any more, and the page still has its empty state and its script.
            Assert.DoesNotContain("<article", page, StringComparison.Ordinal);
            Assert.Contains("Nothing to show here yet", page, StringComparison.Ordinal);
            Assert.Contains("js/homepage", page, StringComparison.Ordinal);
        }

        // Each account remembers its own dismissal, under a key that isn't the user id.
        Assert.Equal(2, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(keys, key => key == adminUser.Id.ToString(CultureInfo.InvariantCulture) || key.Length != 16);

        foreach (var client in new[] { user, guest })
        {
            var page = await client.GetStringAsync(Home, Cancel);
            Assert.DoesNotContain("data-hp-ghost", page, StringComparison.Ordinal);
            Assert.DoesNotContain("hp-setup-strip", page, StringComparison.Ordinal);
            Assert.Contains("Nothing to show here yet", page, StringComparison.Ordinal);
        }

        // Once it's set up, it's an ordinary card for everyone and the strip names one widget.
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel));
        var adminPage = await admin.GetStringAsync(Home, Cancel);
        Assert.DoesNotContain("data-hp-ghost=\"test-art\"", adminPage, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"test-art\"", adminPage, StringComparison.Ordinal);
        Assert.Contains("1 widget needs setup:", Strip(adminPage), StringComparison.Ordinal);
        Assert.Contains("data-hp-setup=\"bookmarks\"", Strip(adminPage), StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"test-art\"", await user.GetStringAsync(Home, Cancel), StringComparison.Ordinal);
    }
    [Fact]
    public async Task Every_card_has_the_shared_chrome_with_retry_and_only_co_admins_get_the_settings_link()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestBrokenWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "test-broken", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("chrome-coadmin", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("chrome-user", GroupLevels.User));

        var adminCard = Card(await coAdmin.GetStringAsync(Home, Cancel), "data-hp-widget=\"test-broken\"");
        var userPage = await user.GetStringAsync(Home, Cancel);
        var userCard = Card(userPage, "data-hp-widget=\"test-broken\"");

        // Cards that stop answering leave the grid for one strip under it, empty and hidden until homepage.js fills it.
        Assert.Matches("</article>\\s*</div>\\s*<span [^>]*data-hp-announcement=\"test-broken\"></span>\\s*<section class=\"hp-down-strip\" data-hp-down hidden>\\s*<h2 class=\"hp-down-title\">", userPage);
        Assert.Contains("<span>Not answering (<span data-hp-down-count>0</span>)</span>", userPage, StringComparison.Ordinal);
        Assert.Contains("<ul class=\"hp-down-list\" data-hp-down-list></ul>", userPage, StringComparison.Ordinal);

        foreach (var card in new[] { adminCard, userCard })
        {
            Assert.Contains("<h2 class=\"hp-widget-name\" data-hp-name>Test broken</h2>", card, StringComparison.Ordinal);
            Assert.Contains("class=\"hp-icon-tile\"", card, StringComparison.Ordinal);
            Assert.Contains("data-hp-status data-status=\"loading\"", card, StringComparison.Ordinal);
            Assert.Contains("data-hp-updated", card, StringComparison.Ordinal);
            Assert.Contains("aria-label=\"Refresh Test broken\"", card, StringComparison.Ordinal);
            // Card icon buttons have a 32px hit area (homepage.css); "Updated" can take focus for its exact time.
            Assert.Matches("<button type=\"button\" class=\"hp-icon-button hp-widget-icon-button hp-widget-refresh\" data-hp-refresh", card);
            Assert.Contains("<time class=\"hp-widget-updated\" data-hp-updated tabindex=\"0\"></time>", card, StringComparison.Ordinal);
            // The collapsed row's parts: "not answering since", its Retry and the toggle that shows the whole card.
            Assert.Contains("data-hp-since", card, StringComparison.Ordinal);
            Assert.Matches("<button type=\"button\" class=\"hp-widget-action hp-widget-collapsed-retry\" data-hp-retry>", card);
            var controls = Regex.Match(card, "data-hp-expand aria-expanded=\"false\" aria-controls=\"([^\"]+)\"").Groups[1].Value.Split(' ');
            Assert.Equal(2, controls.Length);
            Assert.All(controls, id => Assert.Matches($"id=\"{id}\"", card));
            Assert.DoesNotContain("data-hp-announcement", card, StringComparison.Ordinal);
            Assert.Matches("data-hp-expand aria-expanded=\"false\"\\s+aria-controls=\"[^\"]+\"\\s+aria-label=\"Show details about Test broken\"", card);
            Assert.Contains("class=\"hp-skeleton\"", card, StringComparison.Ordinal);
            Assert.Matches("<div [^>]*class=\"hp-widget-problem\"[^>]*hidden", card);
            Assert.DoesNotContain("role=\"status\" hidden", card, StringComparison.Ordinal);
            Assert.Contains("<button type=\"button\" class=\"hp-widget-action\" data-hp-retry>Retry</button>", card, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-secret", card, StringComparison.Ordinal);
        }

        Assert.Contains($"href=\"{HomepageCards.AdminPage}\">Fix in settings</a>", adminCard, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix in settings", userCard, StringComparison.Ordinal);
        Assert.Contains("role=\"status\" aria-live=\"polite\" aria-atomic=\"true\" data-hp-announcement=\"test-broken\"", userPage, StringComparison.Ordinal);
        Assert.True(userPage.IndexOf("data-hp-announcement", StringComparison.Ordinal) > userPage.IndexOf("</article>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Repeated_homepage_panes_have_distinct_card_controls()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestBrokenWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest, Order = 1 });
            db.Tabs.Add(new Tab { Name = "Second homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, GroupId = GroupLevels.Guest, Order = 2 });
            db.HomepageItems.Add(new HomepageItem { Type = "test-broken", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();

        var html = await guest.GetStringAsync(Home, Cancel);
        var ids = Regex.Matches(html, "id=\"(hp-widget-[^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        var controls = Regex.Matches(html, "data-hp-expand aria-expanded=\"false\" aria-controls=\"([^\"]+)\"")
            .SelectMany(match => match.Groups[1].Value.Split(' ')).ToArray();
        Assert.Equal(4, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ids.Order(StringComparer.Ordinal), controls.Order(StringComparer.Ordinal));
        Assert.Equal(2, Regex.Count(html, "data-hp-announcement=\"test-broken\""));
    }

    [Fact]
    public void The_problem_panel_only_shows_homepages_own_words_never_the_response()
    {
        // The data route already answers failures with a fixed sentence; the card goes further and picks its text
        // from the status code alone, so whatever an app (or a widget's exception) said never reaches the page.
        var script = File.ReadAllText(Path.Combine(WebRoot(), "js", "homepage.js"));
        var chrome = script[script.IndexOf("// --- Card chrome", StringComparison.Ordinal)..];

        Assert.DoesNotMatch(@"data\??\.(error|problem)\b|\.message\b|response\.text\(|statusText", chrome);
        Assert.Contains("problem-text", chrome, StringComparison.Ordinal);
        Assert.Contains("text.textContent = problem.text", chrome, StringComparison.Ordinal);
        Assert.Contains("announcement.textContent = message", chrome, StringComparison.Ordinal);
        Assert.Contains("details.setAttribute('aria-controls', controls)", chrome, StringComparison.Ordinal);
        var retry = chrome[chrome.IndexOf("const retryCard = card =>", StringComparison.Ordinal)..];
        Assert.Contains("announcement.textContent = ''", retry, StringComparison.Ordinal);
        Assert.True(retry.IndexOf("announcement.textContent = ''", StringComparison.Ordinal) < retry.IndexOf("load(card)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_welcome_widget_is_the_page_header_greeting_and_stays_optional()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("greet-me", GroupLevels.User));
        using var guest = factory.AnonymousClient();

        var page = await user.GetStringAsync(Home, Cancel);
        Assert.Contains("<header class=\"hp-home-header\">", page, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"hp-home-greeting\" data-hp-greeting data-hp-name=\"greet-me\">Hello, greet-me</h1>", page, StringComparison.Ordinal);
        Assert.Contains("<time data-hp-today></time>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-widget=\"welcome\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("/homepage/data/welcome", page, StringComparison.Ordinal);
        Assert.Contains("js/homepage", page, StringComparison.Ordinal);

        var guestPage = await guest.GetStringAsync(Home, Cancel);
        Assert.Contains("<h1 class=\"hp-home-greeting\" data-hp-greeting>Welcome to HomePort</h1>", guestPage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-greeting data-hp-name=", guestPage, StringComparison.Ordinal);

        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Single().Enabled = false;
            await db.SaveChangesAsync();
        });
        Assert.DoesNotContain("data-hp-greeting", await user.GetStringAsync(Home, Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public void Status_colours_are_defined_for_both_themes_and_readable_as_small_text()
    {
        var css = LibraryCss();
        string[] names = ["ok", "warn", "error", "info"];
        var blocks = new[]
        {
            Block(css, ":root {"),
            Block(css, "@media (prefers-color-scheme: dark) {\n  :root {"),
            Block(css, "[data-theme=\"light\"] {"),
            Block(css, "[data-theme=\"dark\"] {"),
        };

        foreach (var block in blocks)
        {
            var surface = Token(block, "surface");
            var background = Token(block, "bg");
            foreach (var name in names)
            {
                var colour = Token(block, name);
                foreach (var behind in new[] { surface, background, Token(block, name + "-bg") })
                {
                    Assert.True(Contrast(colour, behind) >= 4.5, $"--ow-{name} {colour} on {behind}: {Contrast(colour, behind):0.00}");
                }
            }
        }
    }

    [Fact]
    public void The_focus_ring_and_field_outlines_stand_out_in_both_themes()
    {
        var css = LibraryCss();
        var blocks = new[]
        {
            Block(css, ":root {"),
            Block(css, "@media (prefers-color-scheme: dark) {\n  :root {"),
            Block(css, "[data-theme=\"light\"] {"),
            Block(css, "[data-theme=\"dark\"] {"),
        };

        // docs/branding/tokens.md: the ring is the primary colour, and a field's outline needs 3:1 to be seen as one.
        foreach (var block in blocks)
        {
            foreach (var name in new[] { "focus", "input-border" })
            {
                foreach (var behind in new[] { Token(block, "surface"), Token(block, "bg") })
                {
                    var colour = Token(block, name);
                    Assert.True(Contrast(colour, behind) >= 3, $"--ow-{name} {colour} on {behind}: {Contrast(colour, behind):0.00}");
                }
            }
        }

        Assert.Equal("#1d4ed8", Token(blocks[0], "focus"));
        Assert.Equal("#60a5fa", Token(blocks[3], "focus"));
    }

    /// <summary>
    /// app.css's own names for the library's variables: every one that differs between light and dark is named again where
    /// data-theme sets a theme, or it would keep the page's colour there, and none points to a variable the library lacks.
    /// </summary>
    [Fact]
    public void HomePorts_names_follow_the_librarys_variables_in_every_theme()
    {
        var library = LibraryCss();
        var themed = LibraryVariable().Matches(Block(library, "[data-theme=\"dark\"] {")).Select(m => m.Groups[1].Value).ToList();
        var css = File.ReadAllText(Path.Combine(WebRoot(), "app.css")).ReplaceLineEndings("\n");
        var inEveryTheme = Block(css, ":root,\n[data-theme] {");

        Assert.Contains("bg", themed);
        Assert.All(themed, name => Assert.Contains($"--hp-{name}: var(--ow-{name});", inEveryTheme, StringComparison.Ordinal));
        Assert.All(UsedVariable().Matches(css).Select(m => m.Groups[1].Value), name => Assert.Contains($"--ow-{name}:", library, StringComparison.Ordinal));
        // MudBlazor's dialogs sit outside the element with the admin's choice.
        foreach (var theme in new[] { "light", "dark" })
        {
            var chosen = Block(library, $"[data-theme=\"{theme}\"] {{");
            var dialogs = Block(css, $":root:has(.hp-admin[data-theme=\"{theme}\"]) {{");
            foreach (var name in themed.Where(name => Regex.IsMatch(name, "^(ok|warn|error|info)(-bg)?$")))
            {
                Assert.Equal(Token(chosen, name), Token(dialogs, name));
            }
        }
    }

    [GeneratedRegex(@"--ow-([a-z-]+):")]
    private static partial Regex LibraryVariable();

    [GeneratedRegex(@"var\(--ow-([a-z-]+)\)")]
    private static partial Regex UsedVariable();

    [Fact]
    public void Hidden_table_headings_stay_inside_their_table_on_every_admin_page()
    {
        var css = File.ReadAllText(Path.Combine(WebRoot(), "css", "admin.css")).ReplaceLineEndings("\n");

        Assert.Contains("position: relative", Block(css, "\n.mud-table-container {"), StringComparison.Ordinal);
    }

    [Fact]
    public void Widget_status_text_uses_the_status_colours()
    {
        var root = Path.Combine(WebRoot(), "..");
        var styles = Directory.EnumerateFiles(Path.Combine(root, "Homepage", "Widgets"), "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(WebRoot(), "css"), "*.css", SearchOption.AllDirectories))
            .Where(file => !file.EndsWith("SettingsPage.razor", StringComparison.Ordinal));

        // The old hard-coded reds, ambers and greens failed 4.5:1 on the dark surfaces.
        foreach (var file in styles)
        {
            Assert.DoesNotMatch("(?i)#(dc2626|b91c1c|fca5a5|b45309|f59e0b|16a34a)\\b", File.ReadAllText(file));
        }

        var queue = File.ReadAllText(Path.Combine(root, "Homepage", "Widgets", "Arr", "ArrQueueMarkup.razor"));
        Assert.Contains(".hp-arrq-warning .hp-arrq-alert { color: var(--hp-warn); }", queue, StringComparison.Ordinal);
        Assert.Contains(".hp-arrq-error .hp-arrq-alert { color: var(--hp-error); }", queue, StringComparison.Ordinal);
    }

    // The <article> that carries the marker, up to its closing tag (cards don't nest articles).
    private static string Card(string page, string marker)
    {
        var at = page.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, $"No card with {marker}.");
        var start = page.LastIndexOf("<article", at, StringComparison.Ordinal);
        return page[start..(page.IndexOf("</article>", at, StringComparison.Ordinal) + "</article>".Length)];
    }

    private static string Strip(string page)
    {
        var start = page.IndexOf("<aside class=\"hp-setup-strip\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "No setup strip.");
        return page[start..(page.IndexOf("</aside>", start, StringComparison.Ordinal) + "</aside>".Length)];
    }

    private static string Block(string css, string opening)
    {
        var start = css.IndexOf(opening, StringComparison.Ordinal);
        Assert.True(start >= 0, opening);
        return css[start..css.IndexOf('}', start)];
    }

    private static string Token(string block, string name)
    {
        var match = Regex.Match(block, $@"--ow-{Regex.Escape(name)}:\s*(#[0-9a-fA-F]{{6}});");
        Assert.True(match.Success, $"--ow-{name} isn't a #rrggbb colour in {block[..Math.Min(60, block.Length)]}");
        return match.Groups[1].Value;
    }

    private static double Contrast(string a, string b)
    {
        var (first, second) = (Luminance(a), Luminance(b));
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int offset)
        {
            var value = int.Parse(hex.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return value <= .03928 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }

        return (.2126 * Channel(1)) + (.7152 * Channel(3)) + (.0722 * Channel(5));
    }

    [Fact]
    public void The_error_bar_lies_above_the_admin_menu_and_dialogs()
    {
        var css = File.ReadAllText(Path.Combine(WebRoot(), "app.css"));
        var start = css.IndexOf("#blazor-error-ui {", StringComparison.Ordinal);

        Assert.Contains("z-index: calc(var(--mud-zindex-tooltip, 1600) + 1);", css[start..css.IndexOf('}', start)], StringComparison.Ordinal);
    }

    [Fact]
    public void The_error_bar_is_announced_and_takes_the_keyboard()
    {
        Assert.Contains("id=\"blazor-error-ui\" role=\"alert\" tabindex=\"-1\"",
            File.ReadAllText(Path.Combine(WebRoot(), "..", "Components", "Layout", "AdminLayout.razor")), StringComparison.Ordinal);
        // What it does with it is in accessibility.test.mjs.
        Assert.Contains("focus(bar)", File.ReadAllText(Path.Combine(WebRoot(), "js", "admin-focus.js")), StringComparison.Ordinal);
    }

    /// <summary>The shared library's variables; app.css only gives them HomePort's names.</summary>
    private static string LibraryCss() =>
        File.ReadAllText(Path.Combine(WebRoot(), "..", "..", "..", "external", "OwnWaters", "src", "OwnWaters.UI", "wwwroot", "ownwaters.css")).ReplaceLineEndings("\n");

    private static string WebRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository."), "src", "HomePort.Web", "wwwroot");
    }
}
