using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The Bookmarks tab, the Bookmarks homepage widget and the plugin's admin page.</summary>
public sealed class BookmarksPagesTests : IDisposable
{
    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private Task SaveSettingsAsync(object settings) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(BookmarksSettings.Section, settings, Cancel));

    private async Task<HttpClient> ClientAsync(string name, int groupId) => await _factory.SignedInClientAsync(await _factory.AddUserAsync(name, groupId));

    [Fact]
    public async Task The_bookmarks_tab_shows_what_the_caller_may_see()
    {
        await BookmarksCompatTests.SeedPageAsync(_factory);
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Links", Type = TabType.Internal, Url = "/bookmarks", Enabled = true, IsDefault = true, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        using var user = await ClientAsync("tab-user", GroupLevels.User);

        Assert.Contains("Bookmarks are switched off", await user.GetStringAsync(new Uri("/tab/Links", UriKind.Relative), Cancel), StringComparison.Ordinal);

        await SaveSettingsAsync(new { pluginEnabled = true });
        var html = await user.GetStringAsync(new Uri("/tab/Links", UriKind.Relative), Cancel);
        Assert.Contains("css/bookmarks", html, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"hp-visually-hidden\">Bookmarks</h1>", html, StringComparison.Ordinal);
        BookmarksCompatTests.AssertPage(html[html.IndexOf("hp-bookmarks-page", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task The_widget_data_goes_through_the_homepage_gate()
    {
        await BookmarksCompatTests.SeedPageAsync(_factory);
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Enabled = true, RequiredGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        using var guest = _factory.AnonymousClient();
        using var user = await ClientAsync("widget-user", GroupLevels.User);
        var path = new Uri("/homepage/data/bookmarks", UriKind.Relative);

        await AssertErrorAsync(user, path, HttpStatusCode.UnprocessableEntity, "BOOKMARK-enabled was not supplied");
        await SaveSettingsAsync(new { pluginEnabled = true, header = "Links", headerToggle = false });
        await AssertErrorAsync(guest, path, HttpStatusCode.Unauthorized, HomePort.Web.Homepage.HomepageGate.NotApprovedMessage);

        using (var response = await user.GetHomepageDataAsync(path, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var data = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
            Assert.Equal("Links", data.GetProperty("title").GetString());
            Assert.False(data.GetProperty("showTitle").GetBoolean());
            Assert.False(data.GetProperty("empty").GetBoolean());
            var categories = data.GetProperty("categories").EnumerateArray().ToList();
            Assert.Equal(["Home", "Work <stuff>"], categories.Select(c => c.GetProperty("name").GetString()));
            var home = categories[0].GetProperty("bookmarks").EnumerateArray().ToList();
            Assert.Equal(["Sneaky", "Router"], home.Select(b => b.GetProperty("name").GetString()));
            Assert.Equal(JsonValueKind.Null, home[0].GetProperty("url").ValueKind);
            Assert.Equal("#0d9488", home[0].GetProperty("colors").GetProperty("middle").GetString());
            Assert.Equal("RT", home[1].GetProperty("iconText").GetString());
            var docs = Assert.Single(categories[1].GetProperty("bookmarks").EnumerateArray());
            Assert.Equal("https://docs.test/?a=1&b=2", docs.GetProperty("url").GetString());
            Assert.Equal("#0d243c", docs.GetProperty("colors").GetProperty("left").GetString());
        }

        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Single().RequiredGroupId = GroupLevels.CoAdmin;
            await db.SaveChangesAsync(Cancel);
        });
        await AssertErrorAsync(user, path, HttpStatusCode.Forbidden, HomePort.Web.Homepage.HomepageGate.NotApprovedMessage);

        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Single().Enabled = false;
            await db.SaveChangesAsync(Cancel);
        });
        await AssertErrorAsync(user, path, HttpStatusCode.Conflict, "homepageBookmarksEnabled module is not enabled");
    }

    [Fact]
    public async Task The_homepage_shows_the_card_with_its_script_only_while_the_plugin_is_on()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        using var guest = _factory.AnonymousClient();

        Assert.DoesNotContain("data-hp-widget=\"bookmarks\"", await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);

        await SaveSettingsAsync(new { pluginEnabled = true });
        var html = await guest.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        Assert.Contains("data-hp-widget=\"bookmarks\"", html, StringComparison.Ordinal);
        Assert.Contains("data-hp-interval=\"3600000\"", html, StringComparison.Ordinal);
        Assert.Contains("js/widgets/bookmarks", html, StringComparison.Ordinal);
        Assert.Contains("rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_widget_is_registered_with_the_imported_settings_section()
    {
        using var factory = new HomePortFactory();
        var widget = factory.Services.GetRequiredService<HomePort.Web.Homepage.HomepageWidgets>().Find("bookmarks");

        Assert.NotNull(widget);
        Assert.Equal("bookmarks", widget.SettingsSection);
        Assert.Equal("homepageBookmarksEnabled", widget.EnabledKey);
        Assert.Equal(BookmarksAdminPage.Route, widget.Attribute.SettingsPage);
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(BookmarksSettings.Section, new { refreshMs = 600_000 }, Cancel));
        Assert.Equal(600_000, await factory.QueryAsync(db => HomePort.Web.Homepage.HomepageCards.RefreshMsAsync(new SettingsStore(db, TimeProvider.System), widget, Cancel)));
    }

    [Fact]
    public async Task The_admin_page_is_for_co_admins_under_plugins()
    {
        using var coAdmin = await ClientAsync("bm-admin", GroupLevels.CoAdmin);
        using var user = await ClientAsync("bm-plain", GroupLevels.User);

        using var allowed = await coAdmin.GetAsync(new Uri(BookmarksAdminPage.Route, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(BookmarksAdminPage.Route, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Add bookmark", await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Plugins", Assert.Single(AdminNav.Items, i => i.Href == BookmarksAdminPage.Route).Group);
    }

    private static async Task AssertErrorAsync(HttpClient client, Uri path, HttpStatusCode status, string message)
    {
        using var response = await client.GetHomepageDataAsync(path, Cancel);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(message, JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("error").GetString());
    }
}
