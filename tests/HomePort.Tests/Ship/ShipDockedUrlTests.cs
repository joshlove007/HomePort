using HomePort.Data;
using HomePort.Web.Dock;
using HomePort.Web.Homepage.Widgets.Ship;
using HomePort.Web.SelfService;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Ship;

public sealed class ShipDockedUrlTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_docked_SHIP_tab_gives_its_address()
    {
        await using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var other = new Tab { Name = "Other", Type = TabType.Iframe, Url = Dock.FakeDockApp.Origin + "/other" };
        var ship = new Tab { Name = "SHIP", Type = TabType.Iframe, Url = "https://ship.example.com/" };
        db.Tabs.AddRange(other, ship);
        await db.SaveChangesAsync(Cancel);
        var docks = new DockApps { Apps = new() { [other.Id] = new DockApp { Origin = Dock.FakeDockApp.Origin, Manifest = Dock.FakeDockApp.DefaultManifest } } };
        await settings.SaveAsync(DockApps.Section, docks, Cancel);
        Assert.Null(await ShipAdmin.DockedUrlAsync(db, settings, Cancel));

        docks.Apps[ship.Id] = new DockApp
        {
            Origin = "https://ship.example.com",
            ManifestBase = "https://ship.example.com/ship/",
            Manifest = Dock.FakeDockApp.DefaultManifest.Replace("test.fake.ship", ShipAdmin.DockId, StringComparison.Ordinal),
        };
        await settings.SaveAsync(DockApps.Section, docks, Cancel);

        Assert.Equal("https://ship.example.com/ship", await ShipAdmin.DockedUrlAsync(db, settings, Cancel));
    }
}
