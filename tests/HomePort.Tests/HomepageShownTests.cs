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

    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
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

        Health.Tested(Pihole, ok: false);
        Assert.Equal((AdminStatus.Problem, false), await StatusAsync(Pihole));
        Health.Tested(Pihole, ok: true);
        Assert.Equal((AdminStatus.Ok, false), await StatusAsync(Pihole));

        // Another address: what the old one answered says nothing about it.
        await SavePiholeAsync("http://other.example.test", DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal((AdminStatus.Ok, true), await StatusAsync(Pihole));
    }

    [Fact]
    public void A_test_decides_the_status_but_isnt_a_load()
    {
        var health = new WidgetHealth(_clock);
        health.Succeeded(Pihole);
        var loaded = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromMinutes(1));

        health.Tested(Pihole, ok: false);

        Assert.Equal(new WidgetLoads(loaded, null, 0, Failing: true, loaded.AddMinutes(1)), health.Snapshot()[Pihole]);
        Assert.True(health.Snapshot()[Pihole].Holds(loaded));
        Assert.False(health.Snapshot()[Pihole].Holds(loaded.AddMinutes(2)));
    }

    [Fact]
    public void Another_refresh_interval_keeps_what_is_known_but_not_what_was_out_of_date()
    {
        var health = new WidgetHealth(_clock);
        health.Succeeded(Pihole);
        var loaded = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromMinutes(5));

        health.StillHolds(Pihole, loaded.AddMinutes(1));
        Assert.False(health.Snapshot()[Pihole].Holds(loaded.AddMinutes(5)));
        health.StillHolds(Pihole, loaded);
        Assert.True(health.Snapshot()[Pihole].Holds(loaded.AddMinutes(5)));
        health.StillHolds("adguard", null);
        Assert.False(health.Snapshot().ContainsKey("adguard"));
    }

    private Task AddPiholeAsync() => _factory.UpdateAsync(async db =>
    {
        db.HomepageItems.Add(new HomepageItem { Type = Pihole, Enabled = true, Order = 1 });
        await db.SaveChangesAsync(Ct);
        await SaveAsync(db, "http://pi.hole.test", TimeProvider.System);
    });

    private Task SavePiholeAsync(string url, DateTimeOffset at) => _factory.UpdateAsync(db => SaveAsync(db, url, new ManualClock(at)));

    private static Task SaveAsync(HomePortDb db, string url, TimeProvider time) =>
        new SettingsStore(db, time).SaveAsync("homepage.pihole", new Dictionary<string, JsonNode?> { ["url"] = url }, Ct);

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
