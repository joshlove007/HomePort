using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class DashboardImportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Homepage_services_keep_their_group_and_known_logos()
    {
        var (links, error) = DashboardImport.Parse("""
            - Media:
                - Plex:
                    href: https://plex.example.com
                    icon: plex.png
                    widget: { type: plex, key: secret }
                - Downloads:
                    - Grabber:
                        href: http://nas:8080/
                        icon: mdi-download
                - Widget only:
                    widget: { type: x }
                - Templated:
                    href: https://{{HOMEPAGE_VAR_HOST}}/
                - Script:
                    href: javascript:alert(1)
            """);

        Assert.Null(error);
        Assert.Equal(
            [new("Plex", "https://plex.example.com", "Media", "dashboard-icons::plex"), new DashboardLink("Grabber", "http://nas:8080/", "Downloads", "fontawesome::link")],
            links);
    }

    [Fact]
    public void Dashy_and_Homarr_links_are_read()
    {
        var dashy = DashboardImport.Parse("""
            pageInfo: { title: Home }
            sections:
              - name: Network
                items:
                  - title: Router
                    url: https://192.168.1.1
                    icon: https://example.com/router.png
            """);
        var homarr = DashboardImport.Parse("""
            {"categories":[{"id":"c1","name":"Media"}],
             "apps":[{"name":"Sonarr","url":"http://sonarr:8989","behaviour":{"externalUrl":"https://sonarr.example.com"},
                      "appearance":{"iconUrl":""},"area":{"type":"category","properties":{"id":"c1"}}}]}
            """);

        Assert.Equal([new("Router", "https://192.168.1.1", "Network", "https://example.com/router.png")], dashy.Links);
        Assert.Equal([new("Sonarr", "https://sonarr.example.com", "Media", "dashboard-icons::sonarr")], homarr.Links);
        Assert.NotNull(DashboardImport.Parse("just words").Error);
        Assert.NotNull(DashboardImport.Parse("sections: [").Error);
        // Aliases could stand for billions of entries.
        Assert.Contains("aliases", DashboardImport.Parse("a: &a [x]\nsections: [*a, *a]").Error, StringComparison.Ordinal);
        var flow = DashboardImport.Parse("{sections: [{name: Network, items: [{title: Router, url: 'https://router.example'}]}]}");
        Assert.Equal("Router", Assert.Single(flow.Links).Name);
    }

    [Fact]
    public async Task Chosen_links_become_new_window_tabs_in_their_category()
    {
        await using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var admin = new CurrentUser(null, "admin", GroupLevels.Admin, null);
        DashboardLink[] links = [new("Plex", "https://plex.example.com", "Media", "dashboard-icons::plex"), new("Sonarr", "https://sonarr.example.com", "media", "fontawesome::link")];

        Assert.Null(await AdminWrite.RunAsync(db, () => DashboardImport.AddAsync(db, admin, TimeProvider.System, links, GroupLevels.AnySignedIn,
            scope.ServiceProvider.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>(), Confirmed.Done, Cancel), Cancel));

        var category = await db.Categories.AsNoTracking().SingleAsync(c => c.Name == "Media", Cancel);
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.CategoryId == category.CategoryId).OrderBy(t => t.Order).ToListAsync(Cancel);
        Assert.Equal(["Plex", "Sonarr"], tabs.Select(t => t.Name));
        Assert.All(tabs, t => Assert.Equal((TabType.NewWindow, GroupLevels.AnySignedIn, true), (t.Type, t.GroupId, t.Enabled)));
    }
}
