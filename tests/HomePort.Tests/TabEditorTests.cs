using HomePort.Data;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class TabEditorTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public TabEditorTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_tabs_from_the_editor_are_enabled_but_compat_ones_are_not()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();

        Assert.True((await TabRules.NewForEditorAsync(db, Ct)).Enabled);
        Assert.False((await TabRules.NewAsync(db, Ct)).Enabled);
    }

    [Fact]
    public async Task Lists_show_who_sees_a_tab_in_words_not_group_numbers()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(
                new Tab { Name = "Signed-in app", Url = "https://a.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.AnySignedIn },
                new Tab { Name = "Open app", Url = "https://b.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.Guest },
                new Tab { Name = "Range app", Url = "https://c.test", Image = "dashboard-icons::plex", Enabled = true, GroupId = GroupLevels.User, GroupIdMax = GroupLevels.SuperUser });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("labels-admin", GroupLevels.Admin));

        var tabs = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct);
        var groups = await client.GetStringAsync(new Uri("/admin/groups", UriKind.Relative), Ct);

        Assert.Contains("Anyone signed in", tabs, StringComparison.Ordinal);
        Assert.Contains("Everyone", tabs, StringComparison.Ordinal);
        Assert.Contains("Super Users to Users", tabs, StringComparison.Ordinal);
        // Text and tooltips only: the page's persisted state is base64 and can contain any digits.
        Assert.DoesNotMatch(@">[^<]*\b99[89]\b[^<]*<|title=""[^""]*\b99[89]\b", tabs);
        Assert.DoesNotMatch(@"Group \d", tabs);
        Assert.Contains("Not signed in", groups, StringComparison.Ordinal);
        Assert.DoesNotMatch(@">[^<]*\b99[89]\b[^<]*<", groups);
        Assert.DoesNotContain("Level", groups, StringComparison.Ordinal);
    }

    [Fact]
    public void Dashboard_icons_are_found_and_suggested_from_a_tab_name()
    {
        Assert.Equal("sonarr", DashboardIcons.Search("sonarr", 5)[0]);
        Assert.Equal("home-assistant", DashboardIcons.Suggest("Home Assistant"));
        Assert.Equal("home-assistant", DashboardIcons.Suggest("homeassistant"));
        Assert.Null(DashboardIcons.Suggest("no such app at all"));
    }
}
