using System.Net.Http.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Dock;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>SHIP's pages and cards on HomePort's own pages while HomePort follows it, and none of it otherwise.</summary>
public sealed class ShipDockedTests : IAsyncLifetime
{
    private const string AllPages = """{"user":"/admin/users/{id}","group":"/admin/objects/{id}","users/new":"/admin/new/user","groups/new":"/admin/new/group"}""";
    private const string OnlyPerson = """{"user":"/admin/users/{id}"}""";

    private readonly OidcTestApp _test = new();
    private readonly FakeDockApp _ship = new();

    private Guid _robin;
    private Guid _family;
    private Guid _alex;
    private User _alexHere = default!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeShipFeed Feed => _test.Ship;

    public async ValueTask InitializeAsync()
    {
        _test.DockApp = _ship.Handler;
        _ship.Manifest = Manifest(AllPages);
        _alex = Feed.Person("alex");
        _robin = Feed.Person("robin");
        Feed.Person("not-here", email: "not-here@example.com");
        _family = Feed.Group("Family", [_alex, _robin]);
        Feed.Group(null, [_robin]);
        _alexHere = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = _alex);
        await _test.AddUserAsync("robin", GroupLevels.User, change: u => u.DirectoryObjectId = _robin);
        await _test.ConfigureAsync(OidcPresets.Ship);
    }

    public async ValueTask DisposeAsync()
    {
        _test.Dispose();
        await _ship.DisposeAsync();
    }

    [Fact]
    public async Task Docked_the_buttons_open_ships_pages_in_its_tab_and_lead_back()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await ShipAdminAsync();

        var users = await GetAsync(client, "/admin/users");
        Assert.Contains($"/tab/SHIP?at=%2Fadmin%2Fusers%2F{_robin}&amp;back=users", users, StringComparison.Ordinal);
        Assert.Contains("/tab/SHIP?at=%2Fadmin%2Fnew%2Fuser&amp;back=users", users, StringComparison.Ordinal);
        Assert.Contains("not-here@example.com", users, StringComparison.Ordinal);
        Assert.Contains("css/ship-lists", users, StringComparison.Ordinal);
        Assert.DoesNotContain("No way to sign in yet", users, StringComparison.Ordinal);

        var groups = await GetAsync(client, "/admin/groups");
        Assert.Contains($"/tab/SHIP?at=%2Fadmin%2Fobjects%2F{_family}&amp;back=groups", groups, StringComparison.Ordinal);
        Assert.Contains("/tab/SHIP?at=%2Fadmin%2Fnew%2Fgroup&amp;back=groups", groups, StringComparison.Ordinal);
        Assert.Contains("2 people", groups, StringComparison.Ordinal);

        var tab = await GetAsync(client, $"/tab/SHIP?at=%2Fadmin%2Fusers%2F{_robin}&back=users");
        Assert.Contains($"src=\"{FakeIdp.Issuer}/admin/users/{_robin}\"", tab, StringComparison.Ordinal);
        Assert.Contains("<a class=\"hp-pane-back\" href=\"/admin/users\">", tab, StringComparison.Ordinal);
        Assert.DoesNotContain("hp-pane-back", await GetAsync(client, "/tab/SHIP?back=https%3A%2F%2Fevil.example"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_docked_the_buttons_open_ships_own_address()
    {
        await FollowAsync();
        using var client = await ShipAdminAsync();

        var users = await GetAsync(client, "/admin/users");

        Assert.Contains($"{FakeIdp.Issuer}/admin/users/{_robin}?dock_standalone=1", users, StringComparison.Ordinal);
        Assert.Contains($"{FakeIdp.Issuer}/admin/new/user?dock_standalone=1", users, StringComparison.Ordinal);
        Assert.Contains($"{FakeIdp.Issuer}/admin/objects/{_family}?dock_standalone=1", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_ship_with_only_the_page_for_a_person_gets_no_other_button(bool docked)
    {
        _ship.Manifest = Manifest(OnlyPerson);
        await FollowAsync();
        if (docked)
        {
            await DockAsync(OnlyPerson);
        }

        using var client = await ShipAdminAsync();

        var users = await GetAsync(client, "/admin/users");
        Assert.Contains("Edit robin in SHIP", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Add user", users, StringComparison.Ordinal);
        var groups = await GetAsync(client, "/admin/groups");
        Assert.Contains("Family", groups, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit and members", groups, StringComparison.Ordinal);
        Assert.DoesNotContain("Add group in SHIP", groups, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_ship_that_says_nothing_about_pages_gets_no_buttons(bool docked)
    {
        _ship.Manifest = docked ? FakeDockApp.DefaultManifest : "not json";
        await FollowAsync();
        if (docked)
        {
            await DockAsync(null);
        }

        using var client = await ShipAdminAsync();

        var users = await GetAsync(client, "/admin/users");
        Assert.DoesNotContain("in SHIP\"", users, StringComparison.Ordinal);
        Assert.Contains("Open SHIP", users, StringComparison.Ordinal);
        Assert.Equal(docked, users.Contains("check for updates", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("helpdesk")]
    [InlineData(null)]
    public async Task Only_ships_admins_see_the_buttons_as_of_their_last_sign_in(string? role)
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var admin = await ShipAdminAsync();
        Assert.Contains("Edit robin in SHIP", await GetAsync(admin, "/admin/users"), StringComparison.Ordinal);

        using var client = await SignInAsync(role is null ? [] : [role]);

        var users = await GetAsync(client, "/admin/users");
        Assert.Contains("robin", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit robin in SHIP", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit and members", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Whoever_hasnt_signed_in_with_ship_since_is_told_to()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await _test.SignedInClientAsync(_alexHere);

        var users = await GetAsync(client, "/admin/users");

        Assert.Contains("sign in to HomePort with SHIP again", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit robin in SHIP", users, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_local_account_never_gets_a_ship_button_or_card()
    {
        var namesake = Feed.Person("spare-key");
        await FollowAsync();
        await DockAsync(AllPages);
        var local = await _test.AddUserAsync("spare-key", GroupLevels.Admin, change: u => (u.IsLocalAccount, u.DirectoryObjectId) = (true, namesake));
        using var admin = await ShipAdminAsync();
        // Somebody in SHIP who happens to have its name and id is another person, below the accounts.
        var users = (await GetAsync(admin, "/admin/users")).Split("id=\"ship-without-account\"");
        Assert.DoesNotContain("Edit spare-key in SHIP", users[0], StringComparison.Ordinal);
        Assert.Contains("Edit spare-key in SHIP", users[1], StringComparison.Ordinal);

        using var client = await _test.SignedInClientAsync(local);
        foreach (var page in new[] { "/account", "/account/security" })
        {
            var html = await GetAsync(client, page);
            Assert.DoesNotContain("data-dock-surface", html, StringComparison.Ordinal);
            Assert.DoesNotContain("in SHIP", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Peoples_own_pages_show_ships_cards_or_lead_there()
    {
        await FollowAsync();
        using var client = await SignInAsync([]);

        Assert.Contains($"{FakeIdp.Issuer}/me?dock_standalone=1", await GetAsync(client, "/account"), StringComparison.Ordinal);
        Assert.Contains($"{FakeIdp.Issuer}/password?dock_standalone=1", await GetAsync(client, "/account/security"), StringComparison.Ordinal);

        await DockAsync(AllPages, surfaces: "");
        Assert.Contains("/tab/SHIP?at=%2Fme", await GetAsync(client, "/account"), StringComparison.Ordinal);
        Assert.Contains("/tab/SHIP?at=%2Fpassword", await GetAsync(client, "/account/security"), StringComparison.Ordinal);

        await DockAsync(AllPages);
        Assert.Contains("data-dock-surface=\"account.profile\"", await GetAsync(client, "/account"), StringComparison.Ordinal);
        Assert.Contains("data-dock-surface=\"account.security\"", await GetAsync(client, "/account/security"), StringComparison.Ordinal);
        // Whatever the cards can do there, SHIP's own pages stay one click away.
        Assert.Contains("/tab/SHIP?at=%2Fme", await GetAsync(client, "/account"), StringComparison.Ordinal);
        Assert.Contains("/tab/SHIP?at=%2Fpassword", await GetAsync(client, "/account/security"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_docked_app_never_stands_in_for_ship()
    {
        await FollowAsync();
        await DockAsync(AllPages, origin: "https://other.example.test");
        using var client = await ShipAdminAsync();

        Assert.DoesNotContain("/tab/SHIP?at", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        Assert.DoesNotContain("data-dock-surface", await GetAsync(client, "/account"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_mode_off_nothing_changes_and_nothing_is_remembered()
    {
        await FollowAsync();
        await SetAsync(on: false);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = OidcPresets.Ship, Issuer = FakeIdp.Issuer, Subject = _alex.ToString(), UserId = _alexHere.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        await DockAsync(AllPages, surfaces: "");
        using var client = await ShipAdminAsync();
        var asked = Feed.Requests.Count;

        foreach (var page in new[] { "/admin/users", "/admin/groups", "/account", "/account/security" })
        {
            var html = await GetAsync(client, page);
            foreach (var mark in new[] { "/tab/SHIP?at", "hp-ship-", "ship-lists", "data-hp-ship", "Checking with SHIP", "in SHIP", "not-here" })
            {
                Assert.False(html.Contains(mark, StringComparison.Ordinal), $"{page}: {mark}");
            }
        }

        Assert.Contains("Add user", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Settings.AnyAsync(s => s.Name == ShipRoles.Section, Ct)));
        Assert.False(await _test.App.Services.GetRequiredService<ShipRefresh>().RequestAsync());
        Assert.Equal(asked, Feed.Requests.Count);
        Assert.Empty(_ship.Requests);
    }

    [Fact]
    public async Task Many_wishes_to_read_ship_become_one_read_and_one_after_it()
    {
        await FollowAsync();
        var refresh = _test.App.Services.GetRequiredService<ShipRefresh>();
        var updates = 0;
        refresh.Updated += () => Interlocked.Increment(ref updates);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new ManualResetEventSlim();
        Feed.Instead = _ =>
        {
            reading.TrySetResult();
            goOn.Wait(TimeSpan.FromSeconds(30), Ct);
            return null;
        };

        var first = refresh.RequestAsync();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // Changed after the first read started, so only the one after it is sure to see it.
        var later = Enumerable.Range(0, 20).Select(_ => refresh.RequestAsync()).ToList();
        goOn.Set();

        Assert.True(await first);
        Assert.All(await Task.WhenAll(later), Assert.True);
        Assert.Equal(2, updates);
    }

    [Theory]
    [InlineData(true, FakeIdp.Issuer, null, 204, true)]
    [InlineData(true, "https://other.example.test", null, 204, false)]
    [InlineData(true, null, null, 204, false)]
    [InlineData(false, FakeIdp.Issuer, null, 204, false)]
    [InlineData(true, FakeIdp.Issuer, "cross-site", 403, false)]
    [InlineData(true, FakeIdp.Issuer, "same-site", 403, false)]
    public async Task News_of_a_change_only_makes_homeport_read_the_ship_it_follows(bool on, string? app, string? site, int status, bool reads)
    {
        await FollowAsync();
        await SetAsync(on);
        using var client = await _test.SignedInClientAsync(_alexHere);
        var refresh = _test.App.Services.GetRequiredService<ShipRefresh>();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.Updated += read.SetResult;
        var before = Feed.Requests.Count;
        using var request = new HttpRequestMessage(HttpMethod.Post, DockChanged.Path) { Content = JsonContent.Create(new { app, id = _robin }) };
        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
        if (reads)
        {
            await read.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        Assert.Equal(reads, Feed.Requests.Count > before);
    }

    [Fact]
    public async Task News_of_a_change_from_somebody_signed_out_is_refused()
    {
        await FollowAsync();
        using var client = _test.Client();
        var before = Feed.Requests.Count;

        using var response = await client.PostAsJsonAsync(DockChanged.Path, new { app = FakeIdp.Issuer }, Ct);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(before, Feed.Requests.Count);
    }

    private static string Manifest(string? manage)
    {
        var node = JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
        node["capabilities"]!.AsArray().Add("surfaces");
        node["surfaces"] = JsonNode.Parse("""
            { "account.profile": { "path": "/dock/surface/profile" }, "account.security": { "path": "/dock/surface/security" }, "admin.user": { "path": "/dock/surface/user" } }
            """);
        if (manage is not null)
        {
            node["manage"] = JsonNode.Parse(manage);
        }

        return node.ToJsonString();
    }

    private Task<bool> DockAsync(string? manage, string surfaces = "account.profile account.security admin.user", string origin = FakeIdp.Issuer) => _test.WithDbAsync(async db =>
    {
        db.Tabs.RemoveRange(db.Tabs.Where(t => t.Name == "SHIP"));
        var tab = new Tab { Name = "SHIP", Url = origin + "/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(Ct);
        var apps = new DockApps();
        apps.Apps[tab.Id] = new DockApp { Origin = origin, Manifest = Manifest(manage), Grants = "theme navigate surfaces", Surfaces = surfaces };
        await new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, apps, Ct);
        return true;
    });

    private async Task FollowAsync()
    {
        await SetAsync(on: true);
        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
    }

    private Task<bool> SetAsync(bool on) => _test.WithDbAsync(async db =>
    {
        await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = on, Issuer = FakeIdp.Issuer }, Ct);
        return true;
    });

    private Task<HttpClient> ShipAdminAsync() => SignInAsync(["admin"]);

    // Alex, a HomePort Admin, through SHIP's own sign-in.
    private async Task<HttpClient> SignInAsync(string[] shipRoles)
    {
        _test.Idp.Claims = FakeIdp.Person(_alex.ToString(), "alex", null);
        _test.Idp.Claims["ship_roles"] = shipRoles;
        _test.SignIns.Clear();
        var client = _test.Client();
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Equal(_alexHere.Id, Assert.Single(_test.SignIns).User.Id);
        return client;
    }

    private static async Task<string> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        // Razor takes "word@if" for an address and shows the code.
        Assert.DoesNotContain("@if", html, StringComparison.Ordinal);
        return html;
    }
}
