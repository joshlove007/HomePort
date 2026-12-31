using System.Net;
using HomePort.Data;
using HomePort.Web.Homepage;

namespace HomePort.Tests.Widgets;

/// <summary>Which address a widget's settings page offers to take over from its app's tab.</summary>
public sealed class TabAddressesTests
{
    [Theory]
    // The local address goes first; a page, a query and a fragment aren't part of it, the app's base path is.
    [InlineData("https://sonarr.example.com/", "http://192.168.1.10:8989/", "http://192.168.1.10:8989/", false)]
    [InlineData("https://sonarr.example.com/", "http://nas:8080/sonarr/calendar?x=1#y", "http://nas:8080/sonarr/", false)]
    [InlineData("https://sonarr.example.com/calendar?key=1", null, "https://sonarr.example.com/", true)]
    [InlineData("http://sonarr.lan:8989", "", "http://sonarr.lan:8989/", false)]
    [InlineData("https://sonarr.example.com/", "http://name:secret@nas:8989/", "https://sonarr.example.com/", true)]
    public void The_local_address_goes_before_the_public_one(string url, string? local, string address, bool isPublic) =>
        Assert.Equal([new TabAddress("Sonarr", address, isPublic)], TabAddresses.For([Tab("Sonarr", url, local)], [], "Sonarr"));

    [Theory]
    [InlineData("https://name:secret@sonarr.example.com/")]
    [InlineData("/sonarr")]
    [InlineData("ftp://sonarr.example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    [InlineData(null)]
    public void An_address_a_widget_cant_use_isnt_offered(string? url) => Assert.Empty(TabAddresses.For([Tab("Sonarr", url)], [], "Sonarr"));

    [Fact]
    public void A_gated_tab_gives_the_address_behind_the_gate()
    {
        var own = new GatedApp { Host = "tv.example.com", BackendUrl = "http://192.168.1.10:8989/base/", TabId = 1 };
        var byHost = new GatedApp { Host = "sonarr.example.com", BackendUrl = "http://192.168.1.11:8989" };
        Assert.Equal([new TabAddress("Sonarr", "http://192.168.1.10:8989/base/", false)], TabAddresses.For([Tab("Sonarr", "https://tv.example.com/", "http://old:1/")], [byHost, own], "Sonarr"));
        Assert.Equal([new TabAddress("Sonarr", "http://192.168.1.11:8989/", false)], TabAddresses.For([Tab("Sonarr", "https://sonarr.example.com/", id: 2)], [byHost, own], "Sonarr"));
    }

    [Theory]
    [InlineData("sonarr 4K", null, "http://nas:1", true)]
    [InlineData("TV shows", "plugins/images/tabs/sonarr.png", "http://nas:1", true)]
    [InlineData("TV shows", null, "http://sonarr:8989", true)]
    [InlineData("TV shows", null, "http://nas:8989", false)]
    [InlineData("Sonarrs", null, "http://nas:1", false)]
    public void A_tab_is_the_apps_by_its_name_icon_or_host(string name, string? image, string url, bool found) =>
        Assert.Equal(found, TabAddresses.For([Tab(name, url, image: image)], [], "Sonarr").Count == 1);

    [Fact]
    public void The_tab_named_after_the_app_comes_first_and_a_page_is_added()
    {
        var found = TabAddresses.For([Tab("Plex requests", "http://nas:5055"), Tab("Plex", "http://nas:32400/web/index.html"), Tab("Plex too", "http://nas:32400")], [], "Plex", "api/");
        Assert.Equal(["http://nas:32400/api/", "http://nas:5055/api/"], found.Select(t => t.Address));
        Assert.Single(TabAddresses.For([Tab("Pihole", "http://nas:80/admin")], [], "Pi-hole"));
    }

    [Fact]
    public async Task The_settings_page_offers_it_to_admins_only_and_keeps_the_saved_address()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(Tab("Sonarr", "https://sonarr.example.com/", "http://192.168.1.10:8989/", id: 0));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        async Task<string> PageAsync(string name, int group)
        {
            using var client = await factory.SignedInClientAsync(await factory.AddUserAsync(name, group));
            return WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/admin/homepage/sonarr", UriKind.Relative), TestContext.Current.CancellationToken));
        }

        var admin = await PageAsync("tab-admin", GroupLevels.Admin);
        Assert.Contains("Use the address of the tab Sonarr", admin, StringComparison.Ordinal);
        Assert.Contains("http://192.168.1.10:8989/", admin, StringComparison.Ordinal);
        Assert.Contains("Add a server", admin, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.10", await PageAsync("tab-coadmin", GroupLevels.CoAdmin), StringComparison.Ordinal);
    }

    private static Tab Tab(string name, string? url, string? local = null, string? image = null, int id = 1) =>
        new() { Id = id, Name = name, Url = url, LocalUrl = local, Image = image, Enabled = true };
}
