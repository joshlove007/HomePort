using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomePort.Tests.Dock;

/// <summary>Section icons (protocol 1.3 §8.2, §11.2, H19): copied when an admin acts, checked, and never in the section's way.</summary>
public sealed class DockIconsTests : IClassFixture<DockIconsTests.Fixture>
{
    private const string Drawing = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"><path d=\"M0 0h24v24z\"/></svg>";

    private static readonly Uri Host = new("https://homepage.example.test/");

    private static readonly int[] One = [1];

    private static readonly string[] Capabilities = ["navigate", "sections"];

    private readonly Fixture _fixture;

    public DockIconsTests(Fixture fixture)
    {
        _fixture = fixture;
        fixture.App.SectionIcons.Clear();
        fixture.App.Requests.Clear();
        fixture.App.FrameAncestors.Add("https://homepage.example.test");
        fixture.Host.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, new DockApps(), CancellationToken.None))
            .GetAwaiter().GetResult();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Fixture : IAsyncDisposable
    {
        public FakeDockApp App { get; } = new();

        public HomePortFactory Host { get; }

        public Fixture() => Host = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://homepage.example.test")],
            TestServices = services => services.AddSingleton(new DockFetchSettings(TimeSpan.FromMinutes(5), (_, _) => new Shared(App.Handler))),
        };

        private sealed class Shared(HttpMessageHandler inner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                using var invoker = new HttpMessageInvoker(inner, disposeHandler: false);
                return await invoker.SendAsync(request, cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await App.DisposeAsync();
        }
    }

    private static string Manifest(params (string Id, string? Icon)[] sections) => JsonSerializer.Serialize(new
    {
        manifestVersion = 1,
        supportedVersions = One,
        id = "ship",
        name = "SHIP",
        capabilities = Capabilities,
        sections = sections.Select(s => s.Icon is null ? (object)new { id = s.Id, label = s.Id, path = "/" + s.Id } : new { id = s.Id, label = s.Id, path = "/" + s.Id, icon = s.Icon }),
    });

    private static DockManifest Parse(string json)
    {
        var manifest = DockManifest.Parse(json, FakeDockApp.Origin, out var errors);
        Assert.True(manifest is not null, string.Join(" ", errors));
        return manifest!;
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _fixture.Host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private async Task<CurrentUser> AdminAsync()
    {
        var user = await _fixture.Host.AddUserAsync("icons-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        using var client = await _fixture.Host.SignedInClientAsync(user);
        string? session = null;
        await _fixture.Host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
    }

    private async Task<int> DockAsync(CurrentUser admin, DockManifest manifest, params string[] grants)
    {
        var draft = new Tab { Name = "Icons " + Guid.NewGuid().ToString("N")[..6], Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User };
        var outcome = await InScopeAsync(services => DockConnect.ConnectManuallyAsync(services, admin, Host, manifest, new DockRequest(grants, [], [], WeakerIsolationAccepted: false), draft, Confirmed.Passed, Ct));
        Assert.True(outcome.Succeeded, outcome.Message);
        return outcome.TabId!.Value;
    }

    private Task<DockApp?> SavedAsync(int tabId) => InScopeAsync(services => DockApps.FindAsync(services.GetRequiredService<SettingsStore>(), tabId, Ct));

    private Task<byte[]> FileAsync(string name) => InScopeAsync(services =>
        File.ReadAllBytesAsync(Path.Combine(IconFiles.Folder(services.GetRequiredService<HomePortOptions>()), name), Ct));

    private void Serve(string name, string svg, string type = "image/svg+xml") => _fixture.App.SectionIcons[name] = (Encoding.UTF8.GetBytes(svg), type);

    [Theory]
    [InlineData("/dock/home.svg", "/dock/home.svg")]
    [InlineData("https://elsewhere.example.test/home.svg", null)]
    [InlineData("//elsewhere.example.test/home.svg", null)]
    [InlineData("/dock/home.svg?v=2", null)]
    [InlineData("/dock/home.svg#part", null)]
    [InlineData("dock/home.svg", null)]
    public void Only_a_plain_path_on_the_app_is_an_icon_and_the_section_stays_either_way(string icon, string? expected)
    {
        var section = Assert.Single(Parse(Manifest(("home", icon))).Sections);
        Assert.Equal(expected, section.Icon);
    }

    [Theory]
    [InlineData(Drawing, true)]
    [InlineData("<?xml version=\"1.0\"?><svg xmlns=\"http://www.w3.org/2000/svg\"><use href=\"#a\"/></svg>", true)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", false)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>", false)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><foreignObject/></svg>", false)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"https://elsewhere.example.test/a.png\"/></svg>", false)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:x=\"http://www.w3.org/1999/xlink\"><a x:href=\"javascript:alert(1)\"/></svg>", false)]
    [InlineData("<!DOCTYPE svg [<!ENTITY a \"b\">]><svg xmlns=\"http://www.w3.org/2000/svg\">&a;</svg>", false)]
    [InlineData("<html><body>no</body></html>", false)]
    [InlineData("not xml", false)]
    public void An_svg_must_be_only_a_drawing(string svg, bool usable) => Assert.Equal(usable, DockIcons.IsUsable(Encoding.UTF8.GetBytes(svg), ".svg"));

    [Fact]
    public async Task Docking_copies_the_icons_it_can_and_keeps_every_section()
    {
        Serve("home", Drawing);
        Serve("script", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>");
        Serve("html", Drawing, "text/html");
        _fixture.App.SectionIcons["big"] = (new byte[DockFetch.MaxIconBytes + 1], "image/png");
        var manifest = Parse(Manifest(("home", "/dock/section/home"), ("script", "/dock/section/script"), ("html", "/dock/section/html"), ("big", "/dock/section/big"),
            ("missing", "/dock/section/missing"), ("plain", null)));

        var dock = (await SavedAsync(await DockAsync(await AdminAsync(), manifest, "navigate", "sections")))!;

        var (id, file) = Assert.Single(dock.SectionIcons);
        Assert.Equal("home", id);
        Assert.Equal(Drawing, Encoding.UTF8.GetString(await FileAsync(file)));
        var tab = new DockedTab(dock, manifest);
        Assert.Equal(6, JsonElement.Parse(tab.SectionsJson).GetArrayLength());
        Assert.Equal($"{{\"home\":\"/images/tabs/{file}\"}}", tab.SectionIconsJson);
    }

    [Fact]
    public async Task Without_sections_nothing_is_fetched()
    {
        Serve("home", Drawing);
        var dock = (await SavedAsync(await DockAsync(await AdminAsync(), Parse(Manifest(("home", "/dock/section/home"))), "navigate")))!;

        Assert.Empty(dock.SectionIcons);
        Assert.DoesNotContain(_fixture.App.Requests, r => r.PathAndQuery.StartsWith("/dock/section/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Checking_for_updates_takes_a_redrawn_icon_and_keeps_the_copy_when_the_app_doesnt_answer()
    {
        Serve("home", Drawing);
        var admin = await AdminAsync();
        var manifest = Parse(Manifest(("home", "/dock/section/home")));
        var tabId = await DockAsync(admin, manifest, "navigate", "sections");
        var first = (await SavedAsync(tabId))!.SectionIcons["home"];

        Assert.False(await InScopeAsync(services => DockConnect.RefreshIconsAsync(services, admin, tabId, manifest, Host, Ct)));

        Serve("home", Drawing.Replace("h24", "h12", StringComparison.Ordinal));
        Assert.True(await InScopeAsync(services => DockConnect.RefreshIconsAsync(services, admin, tabId, manifest, Host, Ct)));
        var second = (await SavedAsync(tabId))!.SectionIcons["home"];
        Assert.NotEqual(first, second);

        _fixture.App.SectionIcons.Clear();
        Assert.False(await InScopeAsync(services => DockConnect.RefreshIconsAsync(services, admin, tabId, manifest, Host, Ct)));
        Assert.Equal(second, (await SavedAsync(tabId))!.SectionIcons["home"]);

        // A new path whose icon can't be had: no icon, never the old one under a new name.
        var moved = Parse(Manifest(("home", "/dock/section/new")));
        Assert.False(new DockUpdate(manifest, moved).NeedsApproval);
        Assert.Contains(new DockUpdate(manifest, moved).Changes, change => change.Contains("icon /dock/section/new", StringComparison.Ordinal));
        Assert.Null(await InScopeAsync(services => DockConnect.UseManifestAsync(services, admin, tabId, moved, Host, Confirmed.Passed, Ct)));
        Assert.Empty((await SavedAsync(tabId))!.SectionIcons);
    }

    [Fact]
    public async Task The_portal_shows_the_copies_unless_the_setting_is_off()
    {
        Serve("home", Drawing);
        var tabId = await DockAsync(await AdminAsync(), Parse(Manifest(("home", "/dock/section/home"))), "navigate", "sections");
        var file = (await SavedAsync(tabId))!.SectionIcons["home"];
        using var client = await _fixture.Host.SignedInClientAsync(await _fixture.Host.AddUserAsync("icons-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User));

        Assert.Contains("/images/tabs/" + file, await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
        using var icon = await client.GetAsync(new Uri("/images/tabs/" + file, UriKind.Relative), Ct);
        Assert.Contains("sandbox", string.Join(' ', icon.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);

        await _fixture.Host.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section, new PortalSettings { SectionIcons = false }, Ct));
        try
        {
            Assert.DoesNotContain("data-dock-icons", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
        }
        finally
        {
            await _fixture.Host.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section, new PortalSettings(), Ct));
        }
    }
}
