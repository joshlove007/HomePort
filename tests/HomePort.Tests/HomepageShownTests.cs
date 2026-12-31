using System.Security.Claims;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using HomePort.Web.Settings;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>What the admin pages say about widgets nobody can see, or whose app was never asked anything.</summary>
public sealed class HomepageShownTests : IDisposable
{
    private const string Pihole = "pihole";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WidgetHealth Health => _factory.Services.GetRequiredService<WidgetHealth>();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Without_a_homepage_tab_the_admin_pages_say_nobody_sees_the_widgets()
    {
        await AddPiholeAsync();
        var admin = await _factory.AddUserAsync("shown-none", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);

        Assert.Contains("Add the homepage tab", await PageAsync(client, "/admin/homepage"), StringComparison.Ordinal);
        Assert.Contains("Add the homepage tab", await PageAsync(client, "/admin/homepage/pihole"), StringComparison.Ordinal);
        // Nobody asked its app anything yet: a dash with words for a screen reader, not one of the four statuses.
        Assert.Matches("Pi-hole</div>\\s*<span class=\"mud-text-secondary\" title=\"Not checked yet[^>]*><span aria-hidden=\"true\">(—|&#x2014;)</span><span class=\"hp-visually-hidden\">Not checked yet</span>",
            await PageAsync(client, "/admin/homepage/pihole"));
        // A widget that's off isn't missed by anyone.
        Assert.DoesNotContain("Add the homepage tab", await PageAsync(client, "/admin/homepage/adguard"), StringComparison.Ordinal);
        var overview = await OverviewAsync(admin);
        Assert.False(overview.Setup.Single(step => step.Href == "/admin/homepage").Done);
        Assert.Equal(HealthLevel.Warn, overview.Health.Single(row => row.Label == "Homepage widgets").Level);

        Assert.Null(await ShowAsync(admin));

        Assert.DoesNotContain("Add the homepage tab", await PageAsync(client, "/admin/homepage"), StringComparison.Ordinal);
        overview = await OverviewAsync(admin);
        Assert.True(overview.Setup.Single(step => step.Href == "/admin/homepage").Done);
        Assert.Equal(HealthLevel.Neutral, overview.Health.Single(row => row.Label == "Homepage widgets").Level);
    }

    [Fact]
    public async Task The_added_tab_comes_first_keeps_the_others_in_order_and_takes_a_free_name()
    {
        await AddTabsAsync(
            new Tab { Name = "homepage", Type = TabType.NewWindow, Url = "https://start.example.com/", Enabled = true, Order = 5 },
            new Tab { Name = "Films", Type = TabType.Iframe, Url = "https://films.example.com/", Enabled = true, IsDefault = true, Order = 2 });
        var admin = await _factory.AddUserAsync("shown-add", GroupLevels.CoAdmin);

        Assert.Null(await ShowAsync(admin));
        // A second click finds it there.
        Assert.Null(await ShowAsync(admin));

        var tabs = await _factory.QueryAsync(db => db.Tabs.OrderBy(tab => tab.Order).ToListAsync(Ct));
        Assert.Equal(["Homepage 2", "Films", "homepage"], tabs.Select(tab => tab.Name));
        Assert.True(tabs[0].Enabled);
        Assert.Equal(TabKind.Homepage, PortalMenu.KindOf(tabs[0].Type, tabs[0].Url));
        Assert.True(tabs[1].IsDefault);
        Assert.Equal(1, await _factory.QueryAsync(db => db.AuditLog.CountAsync(entry => entry.Action == "tab.create", Ct)));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("shown-add-user", GroupLevels.User));
        Assert.Contains("hp-home", await PageAsync(user, "/tab/Homepage%202"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_homepage_tab_that_is_off_is_turned_on_as_it_was()
    {
        await AddTabsAsync(new Tab { Name = "Dashboard", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = false, GroupId = GroupLevels.Admin, Order = 3 });
        var admin = await _factory.AddUserAsync("shown-off", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);

        Assert.Contains("Turn on the Dashboard tab", await PageAsync(client, "/admin/homepage"), StringComparison.Ordinal);
        Assert.Null(await ShowAsync(admin));

        var tab = Assert.Single(await _factory.QueryAsync(db => db.Tabs.ToListAsync(Ct)));
        Assert.Equal((true, GroupLevels.Admin, 3), (tab.Enabled, tab.GroupId, tab.Order));
        Assert.DoesNotContain("Turn on the Dashboard tab", await PageAsync(client, "/admin/homepage"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_install_that_doesnt_use_the_homepage_isnt_asked_about_it_and_its_widgets_ask_nothing()
    {
        await AddPiholeAsync();
        await AddTabsAsync(new Tab { Name = "Dashboard", Type = TabType.Internal, Url = "/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.User, Order = 1 });
        var admin = await _factory.AddUserAsync("off-admin", GroupLevels.Admin);
        var coAdmin = await _factory.AddUserAsync("off-coadmin", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);
        Health.Loaded(Pihole, ok: false, await PrintAsync(Pihole));
        Assert.Equal(1, await FailingMetricAsync());

        Assert.Equal(401, (await TurnOffAsync(coAdmin)).Error!.Status);
        Assert.Contains((await OverviewAsync(admin)).Setup, step => step.Key == SetupChoices.Homepage);
        var (tabs, error) = await TurnOffAsync(admin);

        Assert.Null(error);
        Assert.False(Assert.Single(await _factory.QueryAsync(db => db.Tabs.ToListAsync(Ct))).Enabled);
        Assert.True(Assert.Single(await _factory.QueryAsync(db => db.HomepageItems.ToListAsync(Ct))).Enabled);
        var overview = await OverviewAsync(admin);
        Assert.DoesNotContain(overview.Setup, step => step.Href == "/admin/homepage");
        Assert.DoesNotContain(overview.Health, row => row.Label == "Homepage widgets");
        Assert.Equal(0, await FailingMetricAsync());
        var page = await PageAsync(client, "/admin/homepage");
        Assert.Contains("Use the homepage again", page, StringComparison.Ordinal);
        Assert.DoesNotContain("nobody can see", page, StringComparison.Ordinal);
        Assert.DoesNotContain("nobody can see", await PageAsync(client, "/admin/homepage/pihole"), StringComparison.Ordinal);
        Assert.Contains("module is not enabled", await PageAsync(client, "/api/v2/homepage/pihole/stats"), StringComparison.Ordinal);
        Assert.Equal(1, await _factory.QueryAsync(db => db.AuditLog.CountAsync(entry => entry.Action == "config.update" && entry.Detail == "Homepage: turned off", Ct)));

        // Undo: as it was, the tab's own settings included.
        Assert.Null(await _factory.QueryAsync(db => HomepageTab.UndoTurnOffAsync(db, Caller(admin), TimeProvider.System, tabs, Ct)));
        var tab = Assert.Single(await _factory.QueryAsync(db => db.Tabs.ToListAsync(Ct)));
        Assert.Equal((true, true, GroupLevels.User), (tab.Enabled, tab.IsDefault, tab.GroupId));
        Assert.Contains((await OverviewAsync(admin)).Setup, step => step.Href == "/admin/homepage");
    }

    [Fact]
    public async Task A_homepage_tab_added_anywhere_or_the_button_on_its_page_uses_the_homepage_again()
    {
        await AddPiholeAsync();
        var admin = await _factory.AddUserAsync("again-admin", GroupLevels.Admin);
        Assert.Null((await TurnOffAsync(admin)).Error);
        Assert.True(await OffAsync());

        await AddTabsAsync(new Tab { Name = "Start", Type = TabType.Internal, Url = "/homepage", Enabled = true, GroupId = GroupLevels.User });
        Assert.False(await OffAsync());
        Assert.True((await OverviewAsync(admin)).Setup.Single(step => step.Href == "/admin/homepage").Done);

        await _factory.UpdateAsync(db => db.Tabs.ExecuteDeleteAsync(Ct));
        Assert.True(await OffAsync());
        Assert.Null(await ShowAsync(admin));
        await _factory.UpdateAsync(db => db.Tabs.ExecuteDeleteAsync(Ct));
        Assert.False(await OffAsync());
    }

    [Fact]
    public async Task Only_optional_steps_can_be_hidden_by_admins_and_shown_again()
    {
        var admin = await _factory.AddUserAsync("hide-admin", GroupLevels.Admin);
        var coAdmin = await _factory.AddUserAsync("hide-coadmin", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);
        using var coClient = await _factory.SignedInClientAsync(coAdmin);
        var before = await OverviewAsync(admin);
        Assert.Equal([SetupChoices.Homepage, SetupChoices.Import, SetupChoices.Gate], before.Setup.Select(step => step.Key).OfType<string>());
        Assert.Contains("I don&#x27;t use the homepage", await PageAsync(client, "/admin"), StringComparison.Ordinal);
        Assert.DoesNotContain("hp-checklist-hide", await PageAsync(coClient, "/admin"), StringComparison.Ordinal);

        Assert.NotNull(await HideAsync(coAdmin, SetupChoices.Gate));
        Assert.NotNull(await HideAsync(admin, "two-factor"));
        Assert.Null(await HideAsync(admin, SetupChoices.Gate));
        Assert.Null(await HideAsync(admin, SetupChoices.Import));

        var hidden = await OverviewAsync(admin);
        Assert.Equal((before.Setup.Count - 2, 2), (hidden.Setup.Count, hidden.HiddenSteps));
        Assert.Contains("Show 2 hidden steps", await PageAsync(client, "/admin"), StringComparison.Ordinal);
        Assert.Null(await _factory.QueryAsync(db => SetupChoices.ShowAllAsync(db, Caller(admin), TimeProvider.System, Ct)));
        Assert.Equal(before.Setup.Count, (await OverviewAsync(admin)).Setup.Count);
    }

    private static CurrentUser Caller(User user) => new(user.Id, user.Username, user.GroupId, null);

    private Task<(IReadOnlyList<int> Tabs, HomePort.Web.Admin.AdminError? Error)> TurnOffAsync(User user) =>
        _factory.QueryAsync(db => HomepageTab.TurnOffAsync(db, Caller(user), TimeProvider.System, Ct));

    private Task<HomePort.Web.Admin.AdminError?> HideAsync(User user, string step) =>
        _factory.QueryAsync(db => SetupChoices.SetAsync(db, Caller(user), TimeProvider.System, step, hidden: true, Ct));

    private Task<bool> OffAsync() => _factory.QueryAsync(db => HomepageTab.IsOffAsync(db, new SettingsStore(db, TimeProvider.System), Ct));

    [Fact]
    public async Task Front_door_only_offers_no_homepage_tab()
    {
        await _factory.UpdateAsync(db => PortalMode.SaveAsync(new SettingsStore(db, TimeProvider.System), PortalMode.FrontDoor, Ct));
        var admin = await _factory.AddUserAsync("shown-front-door", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);

        var html = await PageAsync(client, "/admin/homepage");

        Assert.Contains("HomePort is set to Front door only", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Add the homepage tab", html, StringComparison.Ordinal);
        Assert.NotNull(await ShowAsync(admin));
        Assert.Empty(await _factory.QueryAsync(db => db.Tabs.ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_widget_is_only_OK_once_its_app_answered_with_the_settings_it_has_now()
    {
        await AddPiholeAsync();
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 9 });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal((AdminStatus.Ok, true), await StatusAsync(Pihole));
        // HomePort's own card has no app to ask.
        Assert.Equal((AdminStatus.Ok, false), await StatusAsync("welcome"));

        Health.Tested(Pihole, ok: false, await PrintAsync(Pihole));
        Assert.Equal((AdminStatus.Problem, false), await StatusAsync(Pihole));
        var first = await PrintAsync(Pihole);
        Health.Tested(Pihole, ok: true, first);
        Assert.Equal((AdminStatus.Ok, false), await StatusAsync(Pihole));

        // Another address: what the old one answered says nothing about it.
        await SaveAsync("homepage.pihole", "http://other.example.test");
        Assert.Equal((AdminStatus.Ok, true), await StatusAsync(Pihole));
        // Nor does an answer from the old one that arrives only now, good or bad.
        var prints = _factory.Services.GetRequiredService<WidgetPrints>();
        Assert.Null(await prints.IfCurrentAsync(Pihole, first + "0", Health));
        Health.Loaded(Pihole, ok: false, await prints.IfCurrentAsync(Pihole, first, Health));
        Assert.Equal((AdminStatus.Ok, true), await StatusAsync(Pihole));
        Health.Tested(Pihole, ok: true, await PrintAsync(Pihole));
        Health.Loaded(Pihole, ok: false, await prints.IfCurrentAsync(Pihole, first, Health));
        Assert.Equal((AdminStatus.Ok, false), await StatusAsync(Pihole));
    }

    [Fact]
    public async Task What_is_known_goes_by_everything_the_widget_is_asked_with_but_not_by_how_often()
    {
        await SaveAsync("homepage.pihole", "http://pi.hole.test");
        var print = await PrintAsync(Pihole);

        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
            "homepage.pihole", new Dictionary<string, JsonNode?> { ["refreshMs"] = 5000, ["url"] = "http://pi.hole.test" }, Ct));
        Assert.Equal(print, await PrintAsync(Pihole));

        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("homepage.pihole.token", "synthetic-token", Ct);
        Assert.NotEqual(print, await PrintAsync(Pihole));
        Assert.DoesNotContain("synthetic", await PrintAsync(Pihole), StringComparison.OrdinalIgnoreCase);
        // The same settings give another fingerprint in another process, so it says nothing to anyone who sees it.
        using var other = new HomePortFactory();
        await other.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.pihole", new Dictionary<string, JsonNode?> { ["url"] = "http://pi.hole.test" }, Ct));
        Assert.NotEqual(print, await other.QueryAsync(db => other.Services.GetRequiredService<WidgetPrints>().ReadAsync(db, Pihole, Ct)));
    }

    [Theory]
    [InlineData("jellyfin", "sso.jellyfin")]
    [InlineData("overseerr", "sso.seerr")]
    [InlineData("embylivetvtracker", "homepage.emby")]
    [InlineData("calendar", "homepage.sonarr")]
    [InlineData("calendar", "homepage.trakt")]
    [InlineData("sonarrqueue", "homepage.sonarr")]
    [InlineData("netdata", "homepage.netdata.chart2")]
    public async Task Settings_kept_in_another_section_count_too(string type, string section)
    {
        var print = await PrintAsync(type);

        await SaveAsync("homepage.weather", "http://unrelated.example.test");
        Assert.Equal(print, await PrintAsync(type));
        await SaveAsync(section, "http://other.example.test");

        Assert.NotEqual(print, await PrintAsync(type));
        var all = await _factory.QueryAsync(db => _factory.Services.GetRequiredService<WidgetPrints>().ReadAllAsync(db, Ct));
        Assert.Equal(await PrintAsync(type), all[type]);
    }

    [Fact]
    public async Task A_new_key_file_or_custom_ca_counts_as_other_settings()
    {
        var file = Path.Combine(_factory.SecretFilesPath, $"homeport-key-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(file, "synthetic", Ct);
        try
        {
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("sso.seerr", new Dictionary<string, JsonNode?> { ["apiKeyFile"] = "file:" + file }, Ct));
            var print = await PrintAsync("overseerr");
            Assert.Equal(print, await PrintAsync("overseerr"));

            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));

            Assert.NotEqual(print, await PrintAsync("overseerr"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(true, false, false, true)]
    // The form had unsaved changes, somebody else saved another address meanwhile, or the test was refused before it asked.
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public async Task A_test_counts_only_when_the_app_was_asked_with_the_saved_settings(bool asks, bool unsaved, bool savedMeanwhile, bool counts)
    {
        await AddPiholeAsync();
        var page = new ConnectionTest(_factory.Services.GetRequiredService<IServiceScopeFactory>(), new Address("/admin/homepage/pihole?x=1"));
        await page.ReadingAsync();
        if (savedMeanwhile)
        {
            await SaveAsync("homepage.pihole", "http://other.example.test");
        }

        await RunAsync();

        Assert.Equal(counts, await page.FinishAsync(ok: false));
        Assert.Equal(counts ? (AdminStatus.Problem, false) : (AdminStatus.Ok, true), await StatusAsync(Pihole));
        // The same result isn't counted twice, nor another button's.
        Assert.False(await page.FinishAsync(ok: true));
        // Loads weren't touched, so the metric isn't either.
        Assert.Equal(0, await FailingMetricAsync());

        async Task RunAsync()
        {
            page.Start(unsaved);
            if (asks)
            {
                using var client = new HttpClient(new UpstreamReads.Mark(new Microsoft.AspNetCore.Http.HttpContextAccessor()) { InnerHandler = new Unreachable() });
                await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("http://pi.hole.test/"), Ct));
            }
        }
    }

    [Fact]
    public async Task The_metric_counts_failed_loads_of_widgets_that_are_on_with_the_settings_they_have()
    {
        await AddPiholeAsync();
        Health.Loaded(Pihole, ok: false, await PrintAsync(Pihole));
        Health.Loaded("adguard", ok: false, await PrintAsync("adguard"));
        Assert.Equal(1, await FailingMetricAsync());

        await SaveAsync("homepage.pihole", "http://corrected.example.test");

        Assert.Equal(0, await FailingMetricAsync());
    }

    private async Task<int> FailingMetricAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var text = await HomePort.Web.Health.HomePortMetrics.ReadAsync(scope.ServiceProvider, Ct);
        var line = text.Split('\n').Single(line => line.StartsWith("homeport_homepage_widgets_failing ", StringComparison.Ordinal));
        return int.Parse(line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Address : Microsoft.AspNetCore.Components.NavigationManager
    {
        public Address(string path) => Initialize("http://localhost/", "http://localhost" + path);
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("refused"));
    }

    private async Task<string> PrintAsync(string type) =>
        (await _factory.QueryAsync(db => _factory.Services.GetRequiredService<WidgetPrints>().ReadAsync(db, type, Ct)))!;

    private Task AddPiholeAsync() => _factory.UpdateAsync(async db =>
    {
        db.HomepageItems.Add(new HomepageItem { Type = Pihole, Enabled = true, Order = 1 });
        await db.SaveChangesAsync(Ct);
        await SaveAsync(db, "homepage.pihole", "http://pi.hole.test");
    });

    private Task SaveAsync(string section, string url) => _factory.UpdateAsync(db => SaveAsync(db, section, url));

    private static Task SaveAsync(HomePortDb db, string section, string url) =>
        new SettingsStore(db, TimeProvider.System).SaveAsync(section, new Dictionary<string, JsonNode?> { ["url"] = url }, Ct);

    private Task AddTabsAsync(params Tab[] tabs) => _factory.UpdateAsync(async db =>
    {
        db.Tabs.AddRange(tabs);
        await db.SaveChangesAsync(Ct);
    });

    private Task<HomePort.Web.Admin.AdminError?> ShowAsync(User user) => _factory.QueryAsync(db =>
        HomepageTab.ShowAsync(db, new CurrentUser(user.Id, user.Username, user.GroupId, null), TimeProvider.System, Ct));

    private async Task<(AdminStatus Status, bool Unchecked)> StatusAsync(string type)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var rows = await HomepageWidgetRows.LoadAsync(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomepageWidgets>(),
            new ClaimsPrincipal(new ClaimsIdentity()), widget => widget.Type == type);
        var row = Assert.Single(rows);
        return (row.Status, row.Unchecked);
    }

    private async Task<AdminOverview> OverviewAsync(User user)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await AdminOverview.LoadAsync(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, user.GroupId, null), withActivity: false, Ct);
    }

    private static async Task<string> PageAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
