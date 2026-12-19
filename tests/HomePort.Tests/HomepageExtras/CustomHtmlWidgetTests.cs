using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.CustomHtml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

/// <summary>Custom HTML blocks: whatever an admin writes is shown in a sandboxed frame and can never run in HomePort's pages.</summary>
public sealed partial class CustomHtmlWidgetTests : IDisposable
{
    // Every way an admin's HTML could try to run script: a script element, an event handler, a javascript: link, an
    // inline frame of the portal and markup that tries to leave its attribute.
    private const string Hostile = """
        <p>Hello <b>world</b></p>
        <script>alert('script-ran')</script>
        <img src="x" onerror="alert('handler-ran')">
        <a href="javascript:alert('link-ran')">click</a>
        "><svg onload="alert('svg-ran')">
        """;

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private readonly List<AsyncServiceScope> _scopes = [];

    public void Dispose()
    {
        foreach (var scope in _scopes)
        {
            scope.Dispose();
        }

        _factory.Dispose();
    }

    private async Task SetUpAsync(int block = 1, string html = Hostile, bool allowScripts = false, bool enabled = true, int groupId = GroupLevels.User)
    {
        await _factory.UpdateAsync(async db =>
        {
            if (!db.Tabs.Any(tab => tab.Name == "Homepage"))
            {
                db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            }

            db.HomepageItems.Add(new HomepageItem { Type = CustomHtmlSettings.TypeFor(block), Enabled = enabled, Order = 1, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(CustomHtmlSettings.SectionFor(block),
            new CustomHtmlSettings { Html = html, AllowScripts = allowScripts, Title = "Links", Height = 180 }, Cancel);
    }

    private async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("html"), groupId));

    [Fact]
    public async Task The_homepage_only_holds_a_sandboxed_frame_never_the_blocks_html()
    {
        await SetUpAsync();
        using var user = await UserAsync();

        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var card = await user.GetHomepageDataAsync(new Uri("/homepage/data/customhtml01", UriKind.Relative), Cancel);
        var data = JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel));

        Assert.Contains("data-hp-widget=\"customhtml01\"", home, StringComparison.Ordinal);
        var frame = Assert.Single(Frame().Matches(home)).Value;
        Assert.Contains("sandbox=\"allow-popups allow-popups-to-escape-sandbox\"", frame, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", home, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-scripts", frame, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-autosize", frame, StringComparison.Ordinal);
        foreach (var payload in new[] { "-ran", "<b>world</b>", "javascript:", "onerror", "onload" })
        {
            Assert.DoesNotContain(payload, home, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.Matches("^homepage/customhtml/customhtml01\\?v=[0-9a-f]{12}$", data.GetProperty("frame").GetString());
        Assert.Equal(("Links", 180), (data.GetProperty("title").GetString(), data.GetProperty("height").GetInt32()));
        Assert.DoesNotContain("-ran", data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_frame_is_an_opaque_origin_document_where_nothing_runs_by_default()
    {
        await SetUpAsync();
        using var user = await UserAsync();

        using var response = await user.GetAsync(new Uri("/homepage/customhtml/customhtml01", UriKind.Relative), Cancel);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        // The sandbox has no allow-same-origin, so even opened directly the block runs in an opaque origin, and with no
        // allow-scripts neither scripts, handlers nor javascript: links run at all.
        Assert.StartsWith("sandbox allow-popups allow-popups-to-escape-sandbox;", policy, StringComparison.Ordinal);
        Assert.Contains("script-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'self'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-scripts", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-top-navigation", policy, StringComparison.Ordinal);
        Assert.Equal("SAMEORIGIN", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("<base target=\"_blank\">", body, StringComparison.Ordinal);
        Assert.Contains("<p>Hello <b>world</b></p>", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scripts_run_only_when_an_admin_allows_them_and_still_without_same_origin()
    {
        await SetUpAsync(html: "<p id=\"x\"></p><script>document.getElementById('x').textContent = 'hi'</script>", allowScripts: true);
        using var user = await UserAsync();

        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var response = await user.GetAsync(new Uri("/homepage/customhtml/customhtml01", UriKind.Relative), Cancel);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();

        var frame = Assert.Single(Frame().Matches(home)).Value;
        Assert.Contains("sandbox=\"allow-scripts allow-popups allow-popups-to-escape-sandbox\"", frame, StringComparison.Ordinal);
        Assert.Contains("data-hp-autosize", frame, StringComparison.Ordinal);
        // It measures itself, so it needs no hidden copy.
        Assert.DoesNotContain("data-hp-sizer", home, StringComparison.Ordinal);
        Assert.StartsWith("sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox;", policy, StringComparison.Ordinal);
        Assert.Contains("script-src 'unsafe-inline' http: https:", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", policy + home, StringComparison.Ordinal);
        Assert.DoesNotContain("textContent = 'hi'", home, StringComparison.Ordinal);
        Assert.Contains("homeportCustomHtmlHeight", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_block_without_scripts_is_measured_by_a_hidden_copy_that_only_runs_homeports_height_script()
    {
        await SetUpAsync(html: Hostile + "<meta http-equiv=\"refresh\" content=\"0;url=https://elsewhere.example.test/\"><META\thttp-equiv=refresh content=0>");
        using var user = await UserAsync();

        var home = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var card = await user.GetHomepageDataAsync(new Uri("/homepage/data/customhtml01", UriKind.Relative), Cancel);
        var data = JsonElement.Parse(await card.Content.ReadAsStringAsync(Cancel));
        // The copy the page really loads: the card's sizer address, version and all.
        using var response = await user.GetAsync(new Uri("/" + data.GetProperty("sizer").GetString(), UriKind.Relative), Cancel);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();

        // The block's own frame is exactly as strict; the copy beside it is hidden and out of reach.
        var frame = Assert.Single(Frame().Matches(home)).Value;
        Assert.Contains("sandbox=\"allow-popups allow-popups-to-escape-sandbox\"", frame, StringComparison.Ordinal);
        Assert.Contains("<iframe class=\"hp-customhtml-sizer\" data-hp-sizer sandbox=\"allow-scripts\" referrerpolicy=\"no-referrer\" tabindex=\"-1\" aria-hidden=\"true\" inert", home, StringComparison.Ordinal);
        Assert.Matches("^homepage/customhtml/customhtml01\\?size=1&v=[0-9a-f]{12}$", data.GetProperty("sizer").GetString());
        // The same document address as the block's frame, so relative addresses in the block resolve the same in both.
        var frameUrl = new Uri(new Uri("https://portal.example.test/"), data.GetProperty("frame").GetString());
        var sizerUrl = new Uri(new Uri("https://portal.example.test/"), data.GetProperty("sizer").GetString());
        Assert.Equal(frameUrl.AbsolutePath, sizerUrl.AbsolutePath);
        Assert.Equal(new Uri(frameUrl, "logo.png"), new Uri(sizerUrl, "logo.png"));

        // Only HomePort's own height script may run in it: the policy names it by hash, nothing else.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var script = Regex.Match(body, "<script>(.*?)</script>").Groups[1].Value;
        Assert.Contains("homeportCustomHtmlHeight", script, StringComparison.Ordinal);
        Assert.Contains($"script-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)))}';", policy, StringComparison.Ordinal);
        Assert.StartsWith("sandbox allow-scripts;", policy, StringComparison.Ordinal);
        Assert.DoesNotMatch("script-src[^;]*(unsafe|http)", policy);
        Assert.Contains("frame-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("form-action 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("connect-src", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-popups", policy, StringComparison.Ordinal);

        // The block is there to be laid out, but its meta tags can't send the copy anywhere.
        Assert.Contains("<p>Hello <b>world</b></p>", body, StringComparison.Ordinal);
        Assert.DoesNotMatch("(?i)<meta[^>]*refresh", body);
        Assert.Equal(2, Regex.Count(body, "<hp-meta"));
    }

    [Fact]
    public async Task The_measuring_copy_lays_out_what_the_scriptless_frame_shows()
    {
        await SetUpAsync(html: "<meta charset=\"utf-8\"><p>Content</p><META content='a>b' http-equiv=refresh>" +
            "<noscript><p>Without scripts</p></noscript><NOSCRIPT class=x><meta http-equiv=refresh content=0></noscript >");
        using var user = await UserAsync();

        var copy = await user.GetStringAsync(new Uri("/homepage/customhtml/customhtml01?size=1", UriKind.Relative), Cancel);
        var frame = await user.GetStringAsync(new Uri("/homepage/customhtml/customhtml01", UriKind.Relative), Cancel);

        // Metadata becomes an empty element closed at once, so what follows keeps its parent and stays visible, and
        // <noscript> content is laid out as the frame without scripts shows it.
        Assert.Contains("<hp-meta></hp-meta><p>Content</p><hp-meta></hp-meta>" +
            "<hp-noscript><p>Without scripts</p></hp-noscript><hp-noscript><hp-meta></hp-meta></hp-noscript>", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("http-equiv", copy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<noscript", copy, StringComparison.OrdinalIgnoreCase);
        // The block's own frame gets the HTML as written.
        Assert.Contains("<meta charset=\"utf-8\"><p>Content</p>", frame, StringComparison.Ordinal);
        Assert.Contains("<noscript><p>Without scripts</p></noscript>", frame, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_block_follows_its_own_switch_group_and_html()
    {
        await SetUpAsync(block: 3, groupId: GroupLevels.PowerUser);
        await SetUpAsync(block: 5, enabled: false);
        await SetUpAsync(block: 7, html: "  ");
        using var guest = _factory.AnonymousClient();
        using var user = await UserAsync();
        using var power = await UserAsync(GroupLevels.PowerUser);
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        async Task<HttpStatusCode> FrameAsync(HttpClient client, string type)
        {
            using var response = await client.GetAsync(new Uri("/homepage/customhtml/" + type, UriKind.Relative), Cancel);
            Assert.StartsWith("sandbox ", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            // A refusal is an empty document; only an allowed viewer gets the block (still sandboxed).
            Assert.Equal(response.IsSuccessStatusCode, (await response.Content.ReadAsStringAsync(Cancel)).Contains("-ran", StringComparison.Ordinal));
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await FrameAsync(guest, "customhtml03"));
        Assert.Equal(HttpStatusCode.Forbidden, await FrameAsync(user, "customhtml03"));
        Assert.Equal(HttpStatusCode.OK, await FrameAsync(power, "customhtml03"));
        Assert.Equal(HttpStatusCode.Forbidden, await FrameAsync(user, "customhtml03?size=1"));
        Assert.Equal(HttpStatusCode.OK, await FrameAsync(power, "customhtml03?size=1"));
        Assert.Equal(HttpStatusCode.Conflict, await FrameAsync(power, "customhtml05?size=1"));
        Assert.Equal(HttpStatusCode.Conflict, await FrameAsync(power, "customhtml05"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await FrameAsync(power, "customhtml07"));
        Assert.Equal(HttpStatusCode.NotFound, await FrameAsync(power, "customhtml09"));
        Assert.DoesNotContain("data-hp-widget=\"customhtml03\"", await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"customhtml03\"", await power.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        Assert.Contains("data-hp-ghost=\"customhtml07\"", await coAdmin.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);

        // The settings page's preview is for co-admins and up, whether the block is on or not, and just as sandboxed.
        Assert.Equal(HttpStatusCode.OK, await FrameAsync(coAdmin, "customhtml05/preview"));
        using var refused = await user.GetAsync(new Uri("/homepage/customhtml/customhtml05/preview", UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Only_admins_change_the_html_or_scripts_and_the_audit_names_what_changed_not_the_html()
    {
        await SetUpAsync(html: "<p>original</p>");
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Null(await CustomHtmlAdmin.SaveAsync(db, store, TimeProvider.System, coAdmin, 1,
            new CustomHtmlSettings { Html = Hostile, AllowScripts = true, Title = "Mine", Height = 300 }, Cancel));
        var afterCoAdmin = await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(1), Cancel);
        Assert.Equal(("<p>original</p>", false, "Mine", 300), (afterCoAdmin.Html, afterCoAdmin.AllowScripts, afterCoAdmin.Title, afterCoAdmin.Height));

        Assert.Null(await CustomHtmlAdmin.SaveAsync(db, store, TimeProvider.System, admin, 1,
            new CustomHtmlSettings { Html = "<p>new</p>", AllowScripts = true, Title = "Mine", Height = 300 }, Cancel));
        Assert.NotNull(await CustomHtmlAdmin.SaveAsync(db, store, TimeProvider.System, admin, 1, new CustomHtmlSettings { Html = "x", Height = 10 }, Cancel));
        Assert.NotNull(await CustomHtmlAdmin.SaveAsync(db, store, TimeProvider.System, admin, 1,
            new CustomHtmlSettings { Html = new string('x', CustomHtmlSettings.MaxHtmlLength + 1) }, Cancel));

        Assert.Equal(["Custom HTML 1: title, height", "Custom HTML 1: html, scripts allowed"],
            (await _factory.AuditAsync("homepage.update")).Select(entry => entry.Detail));
    }

    [Fact]
    public async Task The_page_saves_every_block_at_once_and_a_block_switched_on_joins_the_others()
    {
        await SetUpAsync(block: 1, html: "<p>one</p>");
        await _factory.UpdateAsync(db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "weather", Enabled = true, Order = 2 });
            db.HomepageItems.Add(new HomepageItem { Type = CustomHtmlSettings.TypeFor(3), Enabled = false, Order = 3 });
            return db.SaveChangesAsync(Cancel);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var widgets = scope.ServiceProvider.GetRequiredService<HomePort.Web.Homepage.HomepageWidgets>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        Task<HomePort.Web.Admin.AdminError?> SaveAsync(IReadOnlyList<CustomHtmlBlock> loaded, IReadOnlyList<CustomHtmlBlock> blocks) =>
            HomePort.Web.Admin.AdminWrite.RunAsync(db, () => CustomHtmlAdmin.SaveBlocksAsync(db, store, widgets, TimeProvider.System, admin, loaded, blocks, Cancel), Cancel);

        var loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var blocks = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        Assert.Equal([1], blocks.Where(block => block.Listed).Select(block => block.Block));
        var three = blocks.Single(block => block.Block == 3);
        (three.Listed, three.Enabled, three.GroupId, three.Settings.Html) = (true, true, GroupLevels.PowerUser, "<p>three</p>");

        Assert.Null(await SaveAsync(loaded, blocks));

        var items = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync(Cancel);
        Assert.Equal(["customhtml01", "customhtml03", "weather"], items.Select(i => i.Type).Where(type => type is "customhtml01" or "customhtml03" or "weather"));
        Assert.Equal((true, GroupLevels.PowerUser), items.Where(i => i.Type == "customhtml03").Select(i => (i.Enabled, i.RequiredGroupId)).Single());
        Assert.Equal("<p>three</p>", (await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(3), Cancel)).Html);

        // Taking a block off the page empties it and switches it off; its number is free for the next one.
        loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        blocks = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        Assert.Equal([1, 3], blocks.Where(block => block.Listed).Select(block => block.Block));
        blocks.Single(block => block.Block == 1).Listed = false;

        Assert.Null(await SaveAsync(loaded, blocks));

        Assert.Equal(string.Empty, (await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(1), Cancel)).Html);
        Assert.False(await db.HomepageItems.Where(i => i.Type == "customhtml01").Select(i => i.Enabled).SingleAsync(Cancel));
        Assert.Equal([3], (await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel)).Where(block => block.Listed).Select(block => block.Block));
        Assert.Contains("Homepage widget 'customhtml03': enabled True, group 3", (await _factory.AuditAsync("homepage.update")).Select(entry => entry.Detail));
    }

    [Fact]
    public async Task Saving_the_page_keeps_what_someone_else_changed_in_another_block_since_it_loaded()
    {
        await SetUpAsync(block: 1, html: "<p>one</p>");
        await SetUpAsync(block: 2, html: "<p>two</p>");
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var widgets = scope.ServiceProvider.GetRequiredService<HomePort.Web.Homepage.HomepageWidgets>();
        var loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var page = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);

        // While the page is open, a script changes block 2 through the config API.
        using var api = await UserAsync(GroupLevels.Admin);
        (await CompatCalls.PutAsync(api, "/api/v2/config", new { customHTML02 = "<p>from a script</p>", homepageCustomHTML02Auth = 3 }))
            .AssertSuccess("Config items updated");
        // The page changes block 1's HTML and block 2's title only.
        page.Single(block => block.Block == 1).Settings.Html = "<p>one, edited</p>";
        page.Single(block => block.Block == 2).Settings.Title = "Renamed";
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);

        Assert.Null(await HomePort.Web.Admin.AdminWrite.RunAsync(db,
            () => CustomHtmlAdmin.SaveBlocksAsync(db, store, widgets, TimeProvider.System, admin, loaded, page, Cancel), Cancel));

        Assert.Equal("<p>one, edited</p>", (await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(1), Cancel)).Html);
        var two = await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(2), Cancel);
        Assert.Equal(("<p>from a script</p>", "Renamed"), (two.Html, two.Title));
        Assert.Equal(GroupLevels.PowerUser, await db.HomepageItems.Where(i => i.Type == "customhtml02").Select(i => i.RequiredGroupId).SingleAsync(Cancel));
    }

    [Fact]
    public async Task Two_blocks_switched_on_together_line_up_after_the_ones_already_shown()
    {
        await SetUpAsync(block: 1, html: "<p>one</p>");
        await _factory.UpdateAsync(db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "weather", Enabled = true, Order = 2 });
            db.HomepageItems.Add(new HomepageItem { Type = CustomHtmlSettings.TypeFor(3), Enabled = false, Order = 3 });
            db.HomepageItems.Add(new HomepageItem { Type = CustomHtmlSettings.TypeFor(4), Enabled = false, Order = 4 });
            return db.SaveChangesAsync(Cancel);
        });
        var (db, store, save) = BlockSaver();
        var loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var page = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        foreach (var block in page.Where(block => block.Block is 3 or 4))
        {
            (block.Listed, block.Enabled, block.Settings.Html) = (true, true, $"<p>{block.Block}</p>");
        }

        Assert.Null(await save(loaded, page));

        var order = await db.HomepageItems.AsNoTracking().OrderBy(i => i.Order).ThenBy(i => i.Id).Select(i => i.Type).ToListAsync(Cancel);
        Assert.Equal(["customhtml01", "customhtml03", "customhtml04", "weather"], order.Where(type => type is "customhtml01" or "customhtml03" or "customhtml04" or "weather"));
    }

    [Fact]
    public async Task A_hidden_block_keeps_its_group_and_its_refresh_survives_other_saves()
    {
        await SetUpAsync(block: 1, html: "<p>one</p>");
        await using (var seed = _factory.Services.CreateAsyncScope())
        {
            // Block 5 has a title but no homepage item; block 1's refresh was set elsewhere (the config API, a strip).
            var settings = seed.ServiceProvider.GetRequiredService<SettingsStore>();
            await settings.SaveAsync(CustomHtmlSettings.SectionFor(5), new CustomHtmlSettings { Title = "Later" }, Cancel);
            await settings.SaveAsync(CustomHtmlSettings.SectionFor(1), new Dictionary<string, object> { ["html"] = "<p>one</p>", ["refreshMs"] = 60_000 }, Cancel);
        }

        var (db, store, save) = BlockSaver();
        var widgets = _factory.Services.GetRequiredService<HomePort.Web.Homepage.HomepageWidgets>();
        var loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var page = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        Assert.Equal(60_000, page.Single(block => block.Block == 1).Settings.RefreshMs);
        var five = page.Single(block => block.Block == 5);
        Assert.True(five.Listed && !five.Enabled);
        five.GroupId = GroupLevels.PowerUser;
        page.Single(block => block.Block == 1).Settings.Title = "Renamed";

        Assert.Null(await save(loaded, page));

        Assert.Equal((false, GroupLevels.PowerUser), await db.HomepageItems.Where(i => i.Type == "customhtml05").Select(i => ValueTuple.Create(i.Enabled, i.RequiredGroupId)).SingleAsync(Cancel));
        Assert.Equal(60_000, await HomePort.Web.Homepage.HomepageCards.RefreshMsAsync(store, widgets.Find("customhtml01")!, Cancel));

        // The block's own refresh field saves through the same diff.
        loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        page = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        Assert.Equal(GroupLevels.PowerUser, page.Single(block => block.Block == 5).GroupId);
        page.Single(block => block.Block == 1).Settings.RefreshMs = 120_000;

        Assert.Null(await save(loaded, page));

        Assert.Equal(120_000, await HomePort.Web.Homepage.HomepageCards.RefreshMsAsync(store, widgets.Find("customhtml01")!, Cancel));
        Assert.Equal("Renamed", (await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(1), Cancel)).Title);
    }

    // The page's save as an admin, in its own scope (disposed with the factory).
    private (HomePortDb Db, SettingsStore Store, Func<IReadOnlyList<CustomHtmlBlock>, IReadOnlyList<CustomHtmlBlock>, Task<HomePort.Web.Admin.AdminError?>> Save) BlockSaver()
    {
        var scope = _factory.Services.CreateAsyncScope();
        _scopes.Add(scope);
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var widgets = scope.ServiceProvider.GetRequiredService<HomePort.Web.Homepage.HomepageWidgets>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        return (db, store, (loaded, page) => HomePort.Web.Admin.AdminWrite.RunAsync(db,
            () => CustomHtmlAdmin.SaveBlocksAsync(db, store, widgets, TimeProvider.System, admin, loaded, page, Cancel), Cancel));
    }

    [Fact]
    public async Task A_block_added_back_saves_the_settings_shown_against_what_it_still_had_stored()
    {
        await using (var seed = _factory.Services.CreateAsyncScope())
        {
            // Not on the page's list (no HTML, no title, no item), but scripts and a height are still stored.
            await seed.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(CustomHtmlSettings.SectionFor(6),
                new CustomHtmlSettings { AllowScripts = true, Height = 600 }, Cancel);
        }

        var (db, store, save) = BlockSaver();
        var loaded = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var page = await CustomHtmlAdmin.LoadBlocksAsync(db, store, Cancel);
        var six = page.Single(block => block.Block == 6);
        Assert.False(six.Listed);
        (six.Listed, six.Enabled, six.Settings.Html, six.Settings.AllowScripts, six.Settings.Height) = (true, true, "<p>six</p>", false, 240);

        Assert.Null(await save(loaded, page));

        var stored = await store.GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(6), Cancel);
        Assert.Equal(("<p>six</p>", false, 240), (stored.Html, stored.AllowScripts, stored.Height));
    }

    [Fact]
    public async Task The_config_api_lets_only_admins_write_a_blocks_html()
    {
        using var admin = await UserAsync(GroupLevels.Admin);
        using var coAdmin = await UserAsync(GroupLevels.CoAdmin);

        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { customHTML02 = "<p>co-admin</p>" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PutAsync(coAdmin, "/api/v2/config", new { homepageCustomHTML02Enabled = true, homepageCustomHTML02Auth = 4 })).AssertSuccess("Config items updated");
        (await CompatCalls.PutAsync(admin, "/api/v2/config", new { customHTML02 = "<p>from a script</p>" })).AssertSuccess("Config items updated");

        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal("<p>from a script</p>", config.GetProperty("customHTML02").GetString());
        Assert.True(config.GetProperty("homepageCustomHTML02Enabled").GetBoolean());
        Assert.Equal(2, config.GetProperty("homepageOrdercustomhtml02").GetInt32());
        Assert.Equal(32, config.GetProperty("homepageOrdercustomhtml03").GetInt32());
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Equal("<p>from a script</p>", (await scope.ServiceProvider.GetRequiredService<SettingsStore>()
            .GetAsync<CustomHtmlSettings>(CustomHtmlSettings.SectionFor(2), Cancel)).Html);
    }

    [Fact]
    public async Task The_frame_may_be_framed_wherever_homeport_itself_may()
    {
        using var embedded = new HomePortFactory { Settings = [("HomePort:FrameAncestors:0", "https://dashboard.example.test")] };
        await embedded.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "customhtml01", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        await using (var scope = embedded.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(CustomHtmlSettings.SectionFor(1), new CustomHtmlSettings { Html = "<p>hi</p>" }, Cancel);
        }

        using var guest = embedded.AnonymousClient();
        using var response = await guest.GetAsync(new Uri("/homepage/customhtml/customhtml01", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.EndsWith("frame-ancestors 'self' https://dashboard.example.test", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.StartsWith("sandbox allow-popups", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [GeneratedRegex("<iframe [^>]*data-hp-customhtml[^>]*>")]
    private static partial Regex Frame();
}
