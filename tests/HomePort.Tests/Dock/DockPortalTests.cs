using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Dock;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

/// <summary>How the portal renders a docked tab's pane (protocol §13.4, §9 deep links).</summary>
public sealed partial class DockPortalTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public DockPortalTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A tab at <paramref name="url"/> docked with the fake app, granted <paramref name="sandbox"/> and <paramref name="permissions"/>.</summary>
    private async Task<string> DockedTabAsync(string url, string sandbox = "allow-downloads allow-top-navigation", string permissions = "clipboard-write camera", bool paused = false)
    {
        var name = "Docked " + Guid.NewGuid().ToString("N")[..6];
        await _factory.UpdateAsync(async db =>
        {
            var tab = new Tab { Name = name, Url = url, Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var apps = await DockApps.LoadAsync(new SettingsStore(db, TimeProvider.System), Ct);
            apps.Apps[tab.Id] = new DockApp
            {
                Origin = FakeDockApp.Origin,
                Manifest = FakeDockApp.DefaultManifest,
                Grants = "theme navigate sections",
                Sandbox = sandbox,
                Permissions = permissions,
                Gated = paused,
                GatedPaused = paused,
            };
            await new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, apps, Ct);
        });
        return name;
    }

    private async Task<string> PaneAsync(string name, string query = "")
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-view-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));
        using var response = await client.GetAsync(new Uri($"/tab/{Uri.EscapeDataString(name)}{query}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        return Pane().Matches(html).Select(m => m.Value).Single(m => m.Contains($"data-tab=\"{name}\"", StringComparison.Ordinal));
    }

    private static string Attribute(string html, string name) =>
        Regex.Match(html, $"\\s{Regex.Escape(name)}=\"([^\"]*)\"").Groups[1].Value.Replace("&#x27;", "'", StringComparison.Ordinal).Replace("&quot;", "\"", StringComparison.Ordinal);

    private static string Frame(string pane) => Regex.Match(pane, "<iframe[^>]*>").Value;

    [Fact]
    public async Task A_docked_pane_gets_the_specs_frame_attributes()
    {
        var name = await DockedTabAsync("https://ship.example.test/");

        var pane = await PaneAsync(name);
        var frame = Frame(pane);

        // The base set plus only the approved extras the host allows: never any top navigation.
        Assert.Equal("allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads", Attribute(frame, "sandbox"));
        Assert.StartsWith("clipboard-write; camera 'none'", Attribute(frame, "allow"), StringComparison.Ordinal);
        Assert.Equal("no-referrer", Attribute(frame, "referrerpolicy"));
        Assert.Equal("dock-v1", Attribute(frame, "name"));
        Assert.Equal("https://ship.example.test", Attribute(pane, "data-dock-origin"));
        Assert.Equal("theme navigate sections", Attribute(pane, "data-dock-grants"));
        Assert.Equal("""[{"id":"home","label":"Home","path":"/"}]""", Attribute(pane, "data-dock-sections"));
        Assert.Equal("""{"max":5,"timeout":500,"min":2}""", Attribute(pane, "data-dock-search"));
    }

    [Fact]
    public async Task A_passkey_grant_from_dock_1_0_is_dropped_from_the_frame()
    {
        var name = await DockedTabAsync("https://ship.example.test/", permissions: "clipboard-write publickey-credentials-get");

        var allow = Attribute(Frame(await PaneAsync(name)), "allow");

        Assert.StartsWith("clipboard-write;", allow, StringComparison.Ordinal);
        Assert.DoesNotContain("publickey", allow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_paused_docking_never_exposes_its_frame_or_grants_to_the_scripts()
    {
        var name = await DockedTabAsync("https://ship.example.test/", paused: true);
        var pane = await PaneAsync(name, "?at=%2Fpeople");

        Assert.Equal(DockGate.Paused, Attribute(pane, "data-dock-pause"));
        Assert.Equal(string.Empty, Attribute(pane, "data-dock-origin"));
        Assert.Equal(string.Empty, Attribute(pane, "data-dock-grants"));
        Assert.Equal(string.Empty, Attribute(Frame(pane), "src"));
        Assert.Contains("Open in a new window", pane, StringComparison.Ordinal);
        Assert.Contains("href=\"https://ship.example.test/people?dock_standalone=1\"", pane, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Links_that_open_a_docked_app_outside_its_tab_say_so_and_other_tabs_links_dont()
    {
        var docked = await DockedTabAsync("https://ship.example.test/");
        var ordinary = await DockedTabAsync("https://elsewhere.example.test/");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-out-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));

        var dockedPane = await PaneAsync(docked, "?at=%2Fpeople%3Fq%3Dann");
        var ordinaryPane = await PaneAsync(ordinary);
        var page = await client.GetStringAsync(new Uri($"/tab/{Uri.EscapeDataString(docked)}", UriKind.Relative), Ct);

        Assert.All(NewWindowLinks(dockedPane, "data-hp-pane-newwindow"), href => Assert.Equal("https://ship.example.test/people?q=ann&amp;dock_standalone=1", href));
        Assert.All(NewWindowLinks(ordinaryPane, "data-hp-pane-newwindow"), href => Assert.Equal("https://elsewhere.example.test/", href));
        Assert.Equal(["https://ship.example.test/?dock_standalone=1"], NewWindowLinks(page, "data-hp-tab-newwindow"));
        // Never the frame itself: in its tab the app isn't standalone.
        Assert.DoesNotContain("dock_standalone", Frame(dockedPane), StringComparison.Ordinal);
    }

    private static List<string> NewWindowLinks(string html, string marker)
    {
        var links = Regex.Matches(html, "<a [^>]*>").Select(m => m.Value).Where(a => a.Contains(marker, StringComparison.Ordinal)).Select(a => Attribute(a, "href")).ToList();
        Assert.NotEmpty(links);
        return links;
    }

    [Fact]
    public void Badge_reads_are_only_offered_for_same_site_https_and_the_granted_capability()
    {
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"pairing\"", "\"badges\":{\"path\":\"/dock/badges\"},\"pairing\"", StringComparison.Ordinal), FakeDockApp.Origin, out _)!;
        var dock = new DockApp { Origin = FakeDockApp.Origin, Grants = "badge" };
        var tab = new DockedTab(dock, manifest);
        Assert.Equal(FakeDockApp.Origin + "/dock/badges", tab.BadgesUrl(new Uri("https://portal.example.test")));
        Assert.Null(tab.BadgesUrl(new Uri("https://other.test")));
        Assert.Null(tab.BadgesUrl(new Uri("http://portal.example.test")));
        dock.Grants = "theme";
        Assert.Null(tab.BadgesUrl(new Uri("https://portal.example.test")));
    }

    [Theory]
    [InlineData("?at=%2Fpeople%3Fq%3Dann", "https://ship.example.test/people?q=ann")]
    [InlineData("?at=%2F%2Fevil.example%2F", "https://ship.example.test/")]
    [InlineData("?at=%2F%09%2Fevil.example", "https://ship.example.test/")]
    [InlineData("?at=https%3A%2F%2Fevil.example%2F", "https://ship.example.test/")]
    public async Task A_deep_link_opens_the_apps_page_only_when_the_path_passes(string query, string src)
    {
        var name = await DockedTabAsync("https://ship.example.test/");

        Assert.Equal(src, Attribute(Frame(await PaneAsync(name, query)), "src"));
    }

    [Fact]
    public async Task A_tab_whose_address_moved_to_another_origin_isnt_docked()
    {
        var name = await DockedTabAsync("https://elsewhere.example.test/");

        var pane = await PaneAsync(name, "?at=%2Fpeople");

        Assert.Equal(string.Empty, Attribute(pane, "data-dock-origin"));
        Assert.DoesNotContain("dock-v1", pane, StringComparison.Ordinal);
        Assert.Equal("https://elsewhere.example.test/", Attribute(Frame(pane), "src"));
    }

    [Fact]
    public async Task People_can_turn_off_search_inside_apps_without_losing_their_navigation_choice()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-pref-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));
        var url = new Uri("/account/preferences", UriKind.Relative);
        using (await SigninFixture.PostFormAsync(client, "203.0.113.7", url, await client.GetStringAsync(url, Ct), "account-navigation", ("NavigationChoice", "launcher")))
        {
        }

        using var saved = await SigninFixture.PostFormAsync(client, "203.0.113.7", url, await client.GetStringAsync(url, Ct), "account-app-search");

        Assert.Equal("/account/preferences?saved=app-search", saved.Headers.Location!.PathAndQuery);
        var portal = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("data-hp-app-search=\"off\"", portal, StringComparison.Ordinal);
        Assert.Contains("data-nav=\"launcher\"", portal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tab_name_with_a_slash_still_opens_from_a_split_deep_link()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "AC/DC Live", Url = "https://acdc.example.test/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-slash-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));

        using var response = await client.GetAsync(new Uri("/tab/AC?at=%2FDC%2520Live", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-hp-initial=\"AC/DC Live\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_split_hash_prefers_the_tab_with_the_whole_name_but_an_at_link_doesnt()
    {
        var prefix = "Band" + Guid.NewGuid().ToString("N")[..6];
        await _factory.UpdateAsync(async db =>
        {
            foreach (var name in new[] { prefix, prefix + "/DC" })
            {
                db.Tabs.Add(new Tab { Name = name, Url = "https://acdc.example.test/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe });
            }

            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-band-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));

        var fromHash = await client.GetStringAsync(new Uri($"/tab/{prefix}?at=%2FDC&hash=1", UriKind.Relative), Ct);
        var atLink = await client.GetStringAsync(new Uri($"/tab/{prefix}?at=%2FDC", UriKind.Relative), Ct);

        Assert.Contains($"data-hp-initial=\"{prefix}/DC\"", fromHash, StringComparison.Ordinal);
        Assert.Contains($"data-hp-initial=\"{prefix}\"", atLink, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_split_hash_keeps_its_flag_through_sign_in()
    {
        using var client = _factory.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync(new Uri("/tab/Members?at=%2FDC&hash=1", UriKind.Relative), Ct);

        Assert.Contains(Uri.EscapeDataString("/tab/Members?at=%2FDC&hash=1"), response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_links_to_a_docked_app_say_its_outside_the_tab_too()
    {
        await DockedTabAsync("https://ship.example.test/");
        var second = "Second " + Guid.NewGuid().ToString("N")[..6];
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = second, Url = "https://ship.example.test/second", Enabled = true, GroupId = GroupLevels.User, Type = TabType.NewWindow });
            db.BookmarkCategories.Add(new BookmarkCategory { Name = "Dock links", CategoryId = 77 });
            db.Bookmarks.Add(new Bookmark { Name = "Bookmarked", Url = "https://ship.example.test/marked", CategoryId = 77, Enabled = true, GroupId = GroupLevels.User });
            db.Bookmarks.Add(new Bookmark { Name = "Elsewhere", Url = "https://router.example.test/", CategoryId = 77, Enabled = true, GroupId = GroupLevels.User });
            var store = new SettingsStore(db, TimeProvider.System);
            var signin = await store.GetAsync<Web.Auth.SigninSettings>(Web.Auth.SigninSettings.Section, Ct);
            (signin.ResetUrl, signin.RegisterUrl) = ("https://ship.example.test/forgot", "https://elsewhere.example.test/register");
            await store.SaveAsync(Web.Auth.SigninSettings.Section, signin, Ct);
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-links-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));
        using var guest = _factory.CreateClient();

        var portal = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        var signIn = await guest.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        var bookmarks = await _factory.QueryAsync(db => Web.Bookmarks.BookmarkPage.LoadAsync(db, GroupLevels.User, Ct));

        Assert.Contains("href=\"https://ship.example.test/second?dock_standalone=1\"", portal, StringComparison.Ordinal);
        Assert.Contains("href=\"https://ship.example.test/forgot?dock_standalone=1\"", signIn, StringComparison.Ordinal);
        Assert.Contains("href=\"https://elsewhere.example.test/register\"", signIn, StringComparison.Ordinal);
        Assert.Equal(["https://ship.example.test/marked?dock_standalone=1", "https://router.example.test/"],
            bookmarks.Single(section => section.Name == "Dock links").Bookmarks.Select(bookmark => bookmark.Url));
    }

    [Fact]
    public async Task The_new_window_links_open_the_deep_linked_page()
    {
        var name = await DockedTabAsync("https://ship.example.test/");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("dock-open-" + Guid.NewGuid().ToString("N")[..6], GroupLevels.User));

        var html = await client.GetStringAsync(new Uri($"/tab/{Uri.EscapeDataString(name)}?at=%2Fpeople", UriKind.Relative), Ct);

        Assert.Contains("href=\"https://ship.example.test/people?dock_standalone=1\" target=\"_blank\"", html, StringComparison.Ordinal);
    }

    [GeneratedRegex("<section class=\"hp-pane\"[^>]*>[\\s\\S]*?<iframe[^>]*>[\\s\\S]*?</section>", RegexOptions.None)]
    private static partial Regex Pane();
}
