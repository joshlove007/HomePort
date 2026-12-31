using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class HomepageAdminTests : IDisposable
{
    private readonly HomePortFactory _factory = new() { TestServices = services => services.AddSingleton(TestArtWidget.Catalog()) };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private HomepageWidgets Widgets => _factory.Services.GetRequiredService<HomepageWidgets>();

    [Fact]
    public async Task The_admin_page_is_for_co_admins_and_in_the_portal_menu_group()
    {
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("hp-co", GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("hp-plain", GroupLevels.User));

        using var allowed = await coAdmin.GetAsync(new Uri("/admin/homepage", UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri("/admin/homepage", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var html = await allowed.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("Custom certificate authority", html, StringComparison.Ordinal);
        Assert.Contains("Welcome", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("Portal", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == "/admin/homepage").Group);
    }

    [Fact]
    public async Task Switched_on_widgets_say_whether_they_still_need_setup_and_the_gallery_offers_the_rest()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, Order = 1 });
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 2 });
            db.HomepageItems.Add(new HomepageItem { Type = "pihole", Enabled = true, Order = 3 });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.pihole",
                new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["url"] = "http://pi.hole.test" }, Cancel);
        });
        var print = await _factory.QueryAsync(db => _factory.Services.GetRequiredService<WidgetPrints>().ReadAsync(db, "pihole", Cancel));
        _factory.Services.GetRequiredService<WidgetHealth>().Loaded("pihole", ok: false, print);
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("hp-status", GroupLevels.CoAdmin));

        using var response = await coAdmin.GetAsync(new Uri("/admin/homepage", UriKind.Relative), Cancel);
        var html = await response.Content.ReadAsStringAsync(Cancel);

        // test-art has no URL yet; Welcome needs nothing; Pi-hole's latest load failed. One word and colour each.
        var shown = html[..html.IndexOf("Widget gallery", StringComparison.Ordinal)];
        Assert.Matches("Test art</div>\\s*<span class=\"ow-status ow-status-setup\"[^>]*>Needs setup", shown);
        Assert.Matches("Welcome</div>\\s*<span class=\"ow-status ow-status-ok\"[^>]*>OK", shown);
        Assert.Matches("Pi-hole</div>\\s*<span class=\"ow-status ow-status-problem\"[^>]*>Problem", shown);

        // The gallery: a search box and category chips, then a tile per widget. Off ones offer Add and no settings
        // yet; ones on the homepage show their status and Settings. Each tile has the widget's logo.
        var gallery = html[html.IndexOf("Widget gallery", StringComparison.Ordinal)..];
        Assert.Contains("aria-label=\"Search widgets\"", gallery, StringComparison.Ordinal);
        Assert.All(WidgetCategories.All, category => Assert.Contains($">{category}<", gallery, StringComparison.Ordinal));
        var plex = Tile(gallery, "Plex");
        Assert.Contains("aria-label=\"Add Plex\"", plex, StringComparison.Ordinal);
        Assert.DoesNotContain("Plex settings", plex, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/plex.svg", plex, StringComparison.Ordinal);
        var pihole = Tile(gallery, "Pi-hole");
        Assert.DoesNotContain("aria-label=\"Add Pi-hole\"", pihole, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Pi-hole settings\"", pihole, StringComparison.Ordinal);
        Assert.Contains("dashboard-icons/svg/pi-hole.svg", pihole, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=\"Add Welcome\"", gallery, StringComparison.Ordinal);
    }

    // A gallery tile, from its <li> to the next.
    private static string Tile(string gallery, string title)
    {
        var name = gallery.IndexOf($"<div class=\"hp-gallery-name\">{title}</div>", StringComparison.Ordinal);
        Assert.True(name >= 0, $"No {title} tile");
        var start = gallery.LastIndexOf("<li class=\"hp-gallery-tile\"", name, StringComparison.Ordinal);
        var end = gallery.IndexOf("</li>", name, StringComparison.Ordinal);
        return gallery[start..end];
    }

    [Fact]
    public async Task Reordering_numbers_the_widgets_and_creates_missing_items_switched_off()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "welcome", Enabled = true, Order = 40 });
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Enabled = true, Order = 1 });
            await db.SaveChangesAsync();
            await HomepageRules.ReorderAsync(db, Widgets, ["test-art", "welcome"], Cancel);
        });

        var items = await _factory.QueryAsync(db => db.HomepageItems.OrderBy(i => i.Order).ToListAsync(Cancel));
        Assert.Equal(["test-art", "welcome", "bookmarks"], items.Select(i => i.Type));
        Assert.Equal([1, 2, 3], items.Select(i => i.Order));
        Assert.False(items[0].Enabled);
        Assert.Equal(GroupLevels.User, items[0].RequiredGroupId);
    }

    [Fact]
    public async Task Saving_an_item_checks_the_group()
    {
        var widget = Widgets.Find("welcome")!;
        await _factory.UpdateAsync(async db =>
        {
            Assert.NotNull(await HomepageRules.SaveItemAsync(db, widget, true, 77, Cancel));
            Assert.Null(await HomepageRules.SaveItemAsync(db, widget, true, GroupLevels.AnySignedIn, Cancel));
            Assert.Null(await HomepageRules.SaveItemAsync(db, widget, true, GroupLevels.Guest, Cancel));
        });

        var item = Assert.Single(await _factory.QueryAsync(db => db.HomepageItems.ToListAsync(Cancel)));
        Assert.Equal((true, GroupLevels.Guest), (item.Enabled, item.RequiredGroupId));
    }

    [Fact]
    public async Task The_refresh_interval_is_written_into_the_widget_settings_without_touching_the_rest()
    {
        var widget = Widgets.Find("test-art")!;
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync("homepage.test-art", new { url = "http://art.test", extra = new { nested = true } }, Cancel);

            Assert.NotNull(await HomepageRules.SetRefreshAsync(settings, widget, 2, Cancel));
            Assert.NotNull(await HomepageRules.SetRefreshAsync(settings, widget, -1, Cancel));
            Assert.Null(await HomepageRules.SetRefreshAsync(settings, widget, 90, Cancel));
            Assert.Equal(90_000, await HomepageCards.RefreshMsAsync(settings, widget, Cancel));
            Assert.Equal("http://art.test", (await settings.GetAsync<TestArtWidget.Settings>("homepage.test-art", Cancel)).Url);

            Assert.Null(await HomepageRules.SetRefreshAsync(settings, widget, null, Cancel));
            Assert.Equal(60_000, await HomepageCards.RefreshMsAsync(settings, widget, Cancel));
        });

        var json = await _factory.QueryAsync(db => db.Settings.Where(s => s.Name == "homepage.test-art").Select(s => s.Json).SingleAsync(Cancel));
        Assert.True(JsonElement.Parse(json).GetProperty("extra").GetProperty("nested").GetBoolean());
    }

    [Fact]
    public async Task Only_certificates_are_accepted_as_the_custom_ca()
    {
        var options = _factory.Services.GetRequiredService<HomePortOptions>();
        using var key = ECDsa.Create();
        using var ca = new CertificateRequest("CN=Test CA", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        Assert.NotNull(await HomepageRules.SaveCustomCaAsync(options, Encoding.ASCII.GetBytes("not a certificate"), Cancel));
        Assert.NotNull(await HomepageRules.SaveCustomCaAsync(options, Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem()), Cancel));
        Assert.False(File.Exists(HomepageSetup.CustomCaPath(options)));

        Assert.Null(await HomepageRules.SaveCustomCaAsync(options, ca.Export(X509ContentType.Cert), Cancel));
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await File.ReadAllTextAsync(HomepageSetup.CustomCaPath(options), Cancel), StringComparison.Ordinal);
        Assert.True(_factory.Services.GetRequiredService<HomePort.Integrations.CustomCertificateAuthority>().IsAvailable);

        HomepageRules.RemoveCustomCa(options);
        Assert.False(File.Exists(HomepageSetup.CustomCaPath(options)));
    }

    [Fact]
    public async Task A_failed_ca_upload_keeps_the_previous_ca_and_leaves_no_temporary_file()
    {
        var options = _factory.Services.GetRequiredService<HomePortOptions>();
        var path = HomepageSetup.CustomCaPath(options);
        using var oldKey = ECDsa.Create();
        using var oldCa = new CertificateRequest("CN=Old CA", oldKey, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var newKey = ECDsa.Create();
        using var newCa = new CertificateRequest("CN=New CA", newKey, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.Null(await HomepageRules.SaveCustomCaAsync(options, oldCa.Export(X509ContentType.Cert), Cancel));
        var before = await File.ReadAllTextAsync(path, Cancel);
        string? written = null;

        // The disk fills up halfway through writing the new CA.
        async Task WriteHalfThenFail(string file, string text, CancellationToken cancellationToken)
        {
            written = file;
            await File.WriteAllTextAsync(file, text[..(text.Length / 2)], cancellationToken);
            throw new IOException("Disk full");
        }

        await Assert.ThrowsAsync<IOException>(() => HomepageRules.SaveCustomCaAsync(options, newCa.Export(X509ContentType.Cert), Cancel, WriteHalfThenFail));

        Assert.NotEqual(path, written);
        Assert.Equal(Path.GetDirectoryName(path), Path.GetDirectoryName(written));
        Assert.Equal(before, await File.ReadAllTextAsync(path, Cancel));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));

        Assert.Null(await HomepageRules.SaveCustomCaAsync(options, newCa.Export(X509ContentType.Cert), Cancel));
        Assert.Equal(newCa.ExportCertificatePem() + "\n", await File.ReadAllTextAsync(path, Cancel));
    }
}
