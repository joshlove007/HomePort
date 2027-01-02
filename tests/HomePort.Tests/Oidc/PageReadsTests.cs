using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Dock;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>How often the account pages and Users read the database: on a busy disk each read is a wait.</summary>
public sealed class PageReadsTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    /// <summary>A few above what they need now. Over it? Look for something that's read again for every provider or question.</summary>
    [Theory]
    [InlineData(true, "/account/security", 72)]
    [InlineData(true, "/account", 44)]
    [InlineData(true, "/admin/users", 53)]
    [InlineData(false, "/account/security", 64)]
    [InlineData(false, "/account", 34)]
    [InlineData(false, "/admin/users", 35)]
    public async Task A_page_reads_the_database_only_so_often(bool ship, string path, int most)
    {
        await using var app = new FakeDockApp();
        _test.DockApp = app.Handler;
        using var client = ship ? await WithShipAsync() : await WithoutShipAsync();
        // What's read once after a start doesn't count.
        await GetAsync(client, path);

        var reads = 0;
        _test.Reads.Before = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.CompletedTask;
        };
        await GetAsync(client, path);
        _test.Reads.Before = null;
        Assert.InRange(reads, 1, most);
    }

    /// <summary>Nothing is remembered from one load to the next, also not for the same person.</summary>
    [Fact]
    public async Task What_another_admin_changes_is_there_at_the_next_load()
    {
        using var client = await WithoutShipAsync();
        Assert.Contains("Work sign-in", await GetAsync(client, "/account/security"), StringComparison.Ordinal);

        await _test.ConfigureAsync(provider: p => p.Name = "Home sign-in");
        var page = await GetAsync(client, "/account/security");
        Assert.Contains("Home sign-in", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Work sign-in", page, StringComparison.Ordinal);

        await _test.ConfigureAsync(provider: p => (p.Name, p.Enabled) = ("Home sign-in", false));
        Assert.DoesNotContain("Home sign-in", await GetAsync(client, "/account/security"), StringComparison.Ordinal);
    }

    private static async Task<string> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<HttpClient> WithoutShipAsync()
    {
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        await _test.ConfigureAsync(provider: p => p.Name = "Work sign-in");
        return await _test.SignedInClientAsync(admin);
    }

    // Following SHIP, with SHIP docked and all of its cards allowed.
    private async Task<HttpClient> WithShipAsync()
    {
        var alex = _test.Ship.Person("alex");
        _test.Ship.Group("Family", [alex]);
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = alex);
        await _test.ConfigureAsync(OidcPresets.Ship);
        var manifest = JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
        manifest["capabilities"]!.AsArray().Add("surfaces");
        manifest["surfaces"] = JsonNode.Parse("""{"account.profile":{"path":"/p"},"account.security":{"path":"/s"},"admin.user":{"path":"/u"},"admin.group":{"path":"/g"}}""");
        manifest["manage"] = JsonNode.Parse("""{"user":"/admin/users/{id}","group":"/admin/objects/{id}"}""");
        await _test.WithDbAsync(async db =>
        {
            var settings = new SettingsStore(db, _test.Time);
            await settings.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer }, Ct);
            var tab = new Tab { Name = "SHIP", Url = FakeIdp.Issuer + "/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var apps = new DockApps();
            apps.Apps[tab.Id] = new DockApp
            {
                Origin = FakeIdp.Issuer,
                Manifest = manifest.ToJsonString(),
                Grants = "theme navigate surfaces changes",
                Surfaces = "account.profile account.security admin.user admin.group",
            };
            await settings.SaveAsync(DockApps.Section, apps, Ct);
            return true;
        });
        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));

        _test.Idp.Claims = FakeIdp.Person(alex.ToString(), "alex", null);
        _test.Idp.Claims["ship_roles"] = new[] { "admin" };
        var client = _test.Client();
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        return client;
    }
}
