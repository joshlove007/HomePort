using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class HomepageTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Widgets_are_found_by_attribute_and_the_sample_is_installed()
    {
        var welcome = Assert.Single(HomepageWidgets.Discover().All, w => w.Type == "welcome");

        Assert.Equal("Welcome", welcome.Title);
        Assert.Equal("homepage.welcome", welcome.SettingsSection);
        Assert.Equal("homepageWelcomeEnabled", welcome.EnabledKey);
        Assert.Equal("/homepage/data/welcome", welcome.DataUrl);
        Assert.Equal(["alpha", "beta"], HomepageWidgets.Discover([typeof(BetaWidget), typeof(AlphaWidget), typeof(string)]).All.Select(w => w.Type).Order());
    }

    [Fact]
    public void Discovery_refuses_duplicate_and_malformed_types()
    {
        Assert.Contains("alpha", Assert.Throws<InvalidOperationException>(() => HomepageWidgets.Discover([typeof(AlphaWidget), typeof(DuplicateAlphaWidget)])).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => HomepageWidgets.Discover([typeof(BadTypeWidget)]));
    }

    [Fact]
    public void Cards_follow_the_order_and_skip_disabled_denied_unknown_and_shadowed_items()
    {
        var widgets = HomepageWidgets.Discover([typeof(AlphaWidget), typeof(BetaWidget), typeof(GammaWidget), typeof(DeltaWidget)]);
        HomepageItem[] items =
        [
            new() { Id = 1, Type = "alpha", Enabled = true, Order = 5, RequiredGroupId = GroupLevels.User },
            new() { Id = 2, Type = "delta", Enabled = true, Order = 2, RequiredGroupId = GroupLevels.Guest },
            new() { Id = 3, Type = "gamma", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.CoAdmin },
            new() { Id = 4, Type = "beta", Enabled = true, Order = 5, RequiredGroupId = GroupLevels.User },
            new() { Id = 5, Type = "unknown", Enabled = true, Order = 0, RequiredGroupId = GroupLevels.Guest },
            // The widget's item is its first row; a later duplicate doesn't bring a disabled widget back.
            new() { Id = 6, Type = "delta", Enabled = false, Order = 1 },
            new() { Id = 7, Type = "alpha", Enabled = false, Order = 9 },
        ];

        Assert.Equal(["alpha", "beta"], HomepageCards.Arrange(items, widgets, GroupLevels.User).Select(c => c.Widget.Type));
        Assert.Equal(["gamma", "alpha", "beta"], HomepageCards.Arrange(items, widgets, GroupLevels.Admin).Select(c => c.Widget.Type));
        Assert.Empty(HomepageCards.Arrange(items, widgets, GroupLevels.Guest));
    }

    [Fact]
    public void The_gate_checks_switches_then_groups()
    {
        var item = new HomepageItem { Type = "plex", Enabled = true, RequiredGroupId = GroupLevels.PowerUser };
        HomepageGateRule[] streamsOff = [new("homepagePlexStreams", false, GroupLevels.Guest)];
        HomepageGateRule[] streamsForAdmins = [new("homepagePlexStreams", true, GroupLevels.Admin)];

        Assert.Null(HomepageGate.Check(item, "homepagePlexEnabled", GroupLevels.PowerUser));
        Assert.Equal(new HomepageGateFailure(409, "homepagePlexEnabled module is not enabled"),
            HomepageGate.Check(new HomepageItem { Type = "plex", Enabled = false, RequiredGroupId = GroupLevels.Admin }, "homepagePlexEnabled", GroupLevels.User));
        Assert.Equal(new HomepageGateFailure(409, "homepagePlexEnabled module is not enabled"), HomepageGate.Check(null, "homepagePlexEnabled", GroupLevels.Admin));
        Assert.Equal(new HomepageGateFailure(409, "homepagePlexStreams module is not enabled"), HomepageGate.Check(item, "homepagePlexEnabled", GroupLevels.User, streamsOff));
        Assert.Equal(new HomepageGateFailure(401, HomepageGate.NotApprovedMessage), HomepageGate.Check(item, "homepagePlexEnabled", GroupLevels.User));
        Assert.Equal(new HomepageGateFailure(401, HomepageGate.NotApprovedMessage), HomepageGate.Check(item, "homepagePlexEnabled", GroupLevels.CoAdmin, streamsForAdmins));
    }

    [Fact]
    public void Refresh_settings_accept_numbers_and_strings_with_a_floor()
    {
        Assert.Equal(60_000, HomepageCards.RefreshMs(null, 60));
        Assert.Equal(15_000, HomepageCards.RefreshMs(JsonSerializer.SerializeToNode(15_000), 60));
        Assert.Equal(600_000, HomepageCards.RefreshMs(JsonSerializer.SerializeToNode("600000"), 60));
        Assert.Equal(HomepageCards.MinRefreshMs, HomepageCards.RefreshMs(JsonSerializer.SerializeToNode(10), 60));
        Assert.Equal(0, HomepageCards.RefreshMs(JsonSerializer.SerializeToNode(0), 60));
        Assert.Equal(60_000, HomepageCards.RefreshMs(JsonSerializer.SerializeToNode("soon"), 60));
    }

    [Fact]
    public async Task The_homepage_shows_each_caller_the_cards_their_group_may_see_with_their_refresh()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(AlphaCatalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "alpha", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.PowerUser });
            await db.SaveChangesAsync();
        });
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("hp-user", GroupLevels.User));
        using var power = await factory.SignedInClientAsync(await factory.AddUserAsync("hp-power", GroupLevels.PowerUser));

        var userPage = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var powerPage = await power.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.DoesNotContain("data-hp-widget=\"alpha\"", userPage, StringComparison.Ordinal);
        Assert.Contains("Nothing to show here yet", userPage, StringComparison.Ordinal);
        Assert.Contains("data-hp-widget=\"alpha\"", powerPage, StringComparison.Ordinal);
        Assert.Contains("data-hp-src=\"/homepage/data/alpha\"", powerPage, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"60000\"", powerPage, StringComparison.Ordinal);
        Assert.Contains("js/homepage", powerPage, StringComparison.Ordinal);

        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.alpha", new { refreshMs = 15_000 }, Cancel));
        Assert.Contains("data-hp-interval=\"15000\"", await power.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_homepage_tabs_share_one_copy_of_the_script_and_stylesheet()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(AlphaCatalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Home", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest, Order = 1 });
            db.Tabs.Add(new Tab { Name = "Dashboard", Type = TabType.Internal, Url = "/homepage", Enabled = true, GroupId = GroupLevels.Guest, Order = 2 });
            db.HomepageItems.Add(new HomepageItem { Type = "alpha", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 2, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();

        var page = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(2, Count(page, "data-hp-widget=\"alpha\""));
        Assert.Equal(2, Count(page, "data-hp-greeting"));
        Assert.Equal(1, Count(page, "js/homepage"));
        Assert.Equal(1, Count(page, "css/homepage"));
        Assert.Contains(" defer", page[page.IndexOf("js/homepage", StringComparison.Ordinal)..], StringComparison.Ordinal);
        var ids = System.Text.RegularExpressions.Regex.Matches(page, "\\sid=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    private static int Count(string text, string value) => text.Split(value).Length - 1;

    internal static HomepageWidgets AlphaCatalog() => HomepageWidgets.Discover([.. typeof(HomepageWidgets).Assembly.GetTypes(), typeof(AlphaWidget)]);

    [Fact]
    public async Task The_data_route_answers_only_callers_who_pass_the_gate()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 1, RequiredGroupId = GroupLevels.PowerUser });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("data-user", GroupLevels.User));
        using var power = await factory.SignedInClientAsync(await factory.AddUserAsync("data-power", GroupLevels.PowerUser));
        var path = new Uri("/homepage/data/welcome", UriKind.Relative);

        // The gate answers first, header or not.
        using (var denied = await guest.GetAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        using (var forbidden = await user.GetHomepageDataAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal(HomepageGate.NotApprovedMessage, (await ReadJsonAsync(forbidden)).GetProperty("error").GetString());
        }

        // Without homepage.js's header (a request another site's page made), nothing is loaded.
        using (var noHeader = await power.GetAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
            Assert.Contains(HomepageEndpoints.RequestHeader, (await ReadJsonAsync(noHeader)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        using (var allowed = await power.GetHomepageDataAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal("no-store", allowed.Headers.CacheControl?.ToString());
            var data = await ReadJsonAsync(allowed);
            Assert.Equal("Welcome back, data-power", data.GetProperty("greeting").GetString());
            Assert.True(data.GetProperty("signedIn").GetBoolean());
        }

        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Single().Enabled = false;
            await db.SaveChangesAsync();
        });
        using (var disabled = await power.GetHomepageDataAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
            Assert.Equal("homepageWelcomeEnabled module is not enabled", (await ReadJsonAsync(disabled)).GetProperty("error").GetString());
        }

        using var unknown = await power.GetHomepageDataAsync(new Uri("/homepage/data/nope", UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Whatever_a_widget_throws_is_answered_as_an_unreachable_app_and_logged_without_its_text()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestBrokenWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-broken", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();

        using (var data = await guest.GetHomepageDataAsync(new Uri("/homepage/data/test-broken", UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.BadGateway, data.StatusCode);
            Assert.Equal("Test broken couldn't be reached.", (await ReadJsonAsync(data)).GetProperty("error").GetString());
        }

        using (var imageRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/homepage/image?source=test-broken&img=a&height=10&width=10", UriKind.Relative)))
        {
            imageRequest.Headers.Add("Sec-Fetch-Site", "same-origin");
            using var image = await guest.SendAsync(imageRequest, Cancel);
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal(HomepageImages.Placeholder, await image.Content.ReadAsByteArrayAsync(Cancel));
        }

        // The widget's own routes, with .WithWidgetErrors(...).
        (await CompatCalls.GetAsync(guest, TestBrokenWidget.CompatPath)).AssertError(HttpStatusCode.InternalServerError, HomepageEndpoints.CompatFailureMessage);
        using (var native = await guest.GetAsync(new Uri(TestBrokenWidget.NativePath, UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.BadGateway, native.StatusCode);
            Assert.Equal("Test broken couldn't be reached.", (await ReadJsonAsync(native)).GetProperty("error").GetString());
        }

        var warnings = factory.Logs.Entries.Where(e => e.Message.Contains("test-broken", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Equal(2, warnings.Count(m => m.Contains(nameof(ArgumentException), StringComparison.Ordinal)));
        Assert.Contains(warnings, m => m.Contains(nameof(InvalidDataException), StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains(nameof(OverflowException), StringComparison.Ordinal));
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Message.Contains("synthetic-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_widgets_own_data_route_can_require_the_homepage_header()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestRegionWidget.Catalog()) };
        using var guest = factory.AnonymousClient();
        var path = new Uri(TestRegionWidget.RegionPath, UriKind.Relative);

        using (var noHeader = await guest.GetAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
            Assert.Contains(HomepageEndpoints.RequestHeader, (await ReadJsonAsync(noHeader)).GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        using var withHeader = await guest.GetHomepageDataAsync(path, Cancel);
        Assert.Equal(HttpStatusCode.OK, withHeader.StatusCode);
        Assert.True((await ReadJsonAsync(withHeader)).GetProperty("playing").GetBoolean());
    }


    [Fact]
    public async Task A_widget_that_is_not_set_up_is_hidden_and_answers_422()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestArtWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();

        Assert.DoesNotContain("data-hp-widget=\"test-art\"", await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/image?source=test-art&img=a&height=10&width=10"))
            .AssertError(HttpStatusCode.UnprocessableEntity, "testURL was not supplied");

        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel));
        Assert.Contains("data-hp-widget=\"test-art\"", await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
}
