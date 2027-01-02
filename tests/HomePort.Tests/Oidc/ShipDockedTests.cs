using System.Net;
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
        Assert.Contains("hp-ship-checking", users, StringComparison.Ordinal);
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
    public async Task Who_is_in_a_group_is_explained_only_when_no_group_opens_here()
    {
        const string hint = "Who is in a group is changed in SHIP";
        await FollowAsync();
        using var client = await ShipAdminAsync();

        // A group can be opened, though none can be added.
        await DockAsync("""{"group":"/admin/objects/{id}"}""");
        Assert.DoesNotContain(hint, await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        // The other way round.
        await DockAsync("""{"groups/new":"/admin/new/group"}""");
        Assert.Contains(hint, await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        // The card alone is enough.
        await DockAsync(null, surfaces: "admin.group");
        Assert.DoesNotContain(hint, await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        // Without a group in the list there's nothing to open, whatever SHIP offers.
        await _test.WithDbAsync(db => db.ShipGroups.ExecuteDeleteAsync(Ct));
        Assert.Contains(hint, await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_apps_status_keeps_its_name_while_homeport_follows_ship()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        await _test.WithDbAsync(async db =>
        {
            var tab = new Tab { Name = "Other app", Url = "https://other.example.test/", Image = "dashboard-icons::ship", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
            var store = new SettingsStore(db, TimeProvider.System);
            var apps = await DockApps.LoadAsync(store, Ct);
            var manifest = JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
            manifest["capabilities"]!.AsArray().Add("status");
            manifest["status"] = JsonNode.Parse("""{ "path": "/api/dock/v1/status" }""");
            apps.Apps[tab.Id] = new DockApp { Origin = "https://other.example.test", Manifest = manifest.ToJsonString(), Grants = "theme status" };
            await store.SaveAsync(DockApps.Section, apps, Ct);
            return true;
        });
        using var ship = await ShipAdminAsync();
        // Browsers only let the page ask another site over https.
        using var client = _test.App.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://home.example.test"), AllowAutoRedirect = false });
        using var signedIn = await client.GetAsync(new Uri($"/test/signin?user={_alexHere.Id}", UriKind.Relative), Ct);

        await _test.WithDbAsync(db => db.Users.Where(u => u.Id != _alexHere.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, true), Ct));
        var users = await GetAsync(client, "/admin/users");
        Assert.Contains("Status in Other app", users, StringComparison.Ordinal);
        // HomePort's own lock says nothing about that app, so its filter doesn't count it.
        Assert.Contains("hp-access-pill-warn\">Locked", users, StringComparison.Ordinal);
        Assert.DoesNotContain("data-locked", users, StringComparison.Ordinal);
        var own = new DockStatusSource("SHIP", FakeIdp.Issuer, FakeIdp.Issuer + "/status", FakeIdp.Issuer);
        Assert.Equal("Status", own.Title(FakeIdp.Issuer));
        Assert.Equal("Status in SHIP", own.Title(null));
    }

    [Fact]
    public async Task Of_two_quick_clicks_only_the_newest_opens_the_window_and_closing_it_drops_what_is_still_on_its_way()
    {
        await using var open = await OpenUsersAsync();
        open.Page.Held = [];
        var (alex, robin) = (open.Page.Click("alex"), open.Page.Click("robin"));

        // The answers come in reverse order: the first click's last.
        open.Page.Held[_robin].SetResult(["Robins group"]);
        await robin;
        open.Page.Held[_alex].SetResult(["Alexs group"]);
        await alex;
        AssertShows(await open.HtmlAsync(), _robin, "robin", "Robins group", "Alexs group");

        // In the order of the clicks too.
        (alex, robin) = (open.Page.Click("alex"), open.Page.Click("robin"));
        open.Page.Held[_alex].SetResult(["Alexs group"]);
        await alex;
        AssertShows(await open.HtmlAsync(), _robin, "robin", "Robins group", "Alexs group");
        open.Page.Held[_robin].SetResult(["Robins group"]);
        await robin;

        alex = open.Page.Click("alex");
        await open.RunAsync(async page =>
        {
            await page.CloseAsync(_robin);
            return null;
        });
        open.Page.Held[_alex].SetResult(["Alexs group"]);
        await alex;
        Assert.DoesNotContain("Alexs group", await open.HtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>HomePort's own editor and SHIP's window: whichever was clicked last, in whatever order the reads finish.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Of_an_editor_and_ships_window_only_the_one_clicked_last_opens(bool shipLast, bool lastReadsFirst)
    {
        await using var open = await OpenUsersAsync();
        var shown = 0;
        open.Services.GetRequiredService<MudBlazor.IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            shown++;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };
        open.Page.Held = [];
        open.Page.HeldFields = new TaskCompletionSource<Dictionary<string, string>>();
        Task edit, ship;
        if (shipLast)
        {
            (edit, ship) = (open.Page.Edit("alex"), open.Page.Click("robin"));
        }
        else
        {
            (ship, edit) = (open.Page.Click("robin"), open.Page.Edit("alex"));
        }

        foreach (var answersShip in new[] { shipLast == lastReadsFirst, shipLast != lastReadsFirst })
        {
            if (answersShip)
            {
                open.Page.Held[_robin].SetResult(["Robins group"]);
                await ship;
            }
            else
            {
                open.Page.HeldFields.SetResult([]);
                await edit;
            }
        }

        Assert.Equal(shipLast ? 0 : 1, shown);
        var html = await open.HtmlAsync();
        if (shipLast)
        {
            AssertShows(html, _robin, "robin", "Robins group", "alex");
        }
        else
        {
            Assert.DoesNotContain("Robins group", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("level")]
    [InlineData("half the level")]
    [InlineData("session")]
    [InlineData("disabled")]
    public async Task Somebody_who_just_lost_their_rights_opens_nobody_on_a_page_that_was_already_open(string lost)
    {
        await using var open = await OpenUsersAsync();
        await _test.WithDbAsync(db => lost switch
        {
            "level" => db.Users.Where(u => u.Id == _alexHere.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, GroupLevels.User), Ct),
            "half the level" => db.Users.Where(u => u.Id == _alexHere.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, GroupLevels.CoAdmin), Ct),
            "disabled" => db.Users.Where(u => u.Id == _alexHere.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true), Ct),
            _ => db.Sessions.Where(s => s.UserId == _alexHere.Id).ExecuteDeleteAsync(Ct),
        });

        await open.Page.Click("robin");

        Assert.DoesNotContain($"data-dock-subject=\"{_robin}\"", await open.HtmlAsync(), StringComparison.Ordinal);
        Assert.Equal(lost == "half the level" ? HomePort.Web.Components.Admin.AdminPage.ChangedMessage : HomePort.Web.Components.Admin.AdminPage.SignedOutMessage, Assert.Single(open.Snackbar.ShownSnackbars).Message);
    }

    /// <summary>A link such as <c>?person=12</c> while SHIP's window is open about somebody else, or still on its way.</summary>
    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.CoAdmin)]
    [InlineData(GroupLevels.User)]
    public async Task A_link_to_somebody_closes_the_window_about_somebody_else(int level)
    {
        await using var open = await OpenUsersAsync();
        await open.Page.Click("alex");
        AssertShows(await open.HtmlAsync(), _alex, "alex", "Family", "nobody else");
        open.Page.Held = [];
        var late = open.Page.Click("alex");
        var answer = open.Page.Held[_alex];
        open.Page.Held = null;
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == _alexHere.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, level), Ct));

        await open.Page.Follow("robin");
        answer.SetResult(["Alexs group"]);
        await late;

        var html = await open.HtmlAsync();
        if (level == GroupLevels.Admin)
        {
            AssertShows(html, _robin, "robin", "Family", "Alexs group");
        }
        else
        {
            Assert.Matches("<h2 id=\"hp-ship-card-name\"[^>]*></h2>", html);
            Assert.DoesNotContain("data-dock-subject=", html, StringComparison.Ordinal);
        }
    }

    /// <summary>The keyboard's way into a row: a button whose click the row hears.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_name_is_a_button_that_says_whether_a_window_opens(bool following)
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await SignInAsync(["admin"], GroupLevels.CoAdmin);
        await _test.AddUserAsync("boss", GroupLevels.Admin);
        await SetAsync(following);

        var users = await GetAsync(client, "/admin/users");

        Assert.Contains("<button type=\"button\" class=\"hp-access-open\" aria-haspopup=\"dialog\">robin</button>", users, StringComparison.Ordinal);
        // An Admin's row only leads to their sessions for a Co-Admin.
        Assert.Contains("<button type=\"button\" class=\"hp-access-open\">boss</button>", users, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_click_on_somebody_opens_the_window_about_them()
    {
        await using var open = await OpenUsersAsync();

        await open.Page.Click("robin");

        AssertShows(await open.HtmlAsync(), _robin, "robin", "Family", "nobody else");
        Assert.Empty(open.Snackbar.ShownSnackbars);
    }

    /// <summary>Two quick clicks, and the first one's window closes just as the second one is opened.</summary>
    [Fact]
    public async Task A_window_that_closed_doesnt_empty_the_next_one()
    {
        await using var open = await OpenUsersAsync();
        await open.Page.Click("alex");
        await open.Page.Click("robin");

        await open.Page.WindowClosedAsync(1);
        AssertShows(await open.HtmlAsync(), _robin, "robin", "Family", "nobody else");

        await open.Page.WindowClosedAsync(2);
        Assert.Matches("<h2 id=\"hp-ship-card-name\"[^>]*></h2>", await open.HtmlAsync());
    }

    // The window's title, its details and SHIP's card are about the same person.
    private static void AssertShows(string html, Guid id, string name, string group, string other)
    {
        var window = html[html.IndexOf("<dialog", StringComparison.Ordinal)..html.IndexOf("</dialog>", StringComparison.Ordinal)];
        Assert.Matches($"<h2 id=\"hp-ship-card-name\"[^>]*>{name}</h2>", window);
        Assert.Contains($"data-dock-subject=\"{id}\"", window, StringComparison.Ordinal);
        Assert.Contains(group, window, StringComparison.Ordinal);
        Assert.DoesNotContain(other, window, StringComparison.Ordinal);
    }

    private async Task<AdminPageRefreshTests.OpenPage<OpenUsers>> OpenUsersAsync()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await ShipAdminAsync();
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == _alexHere.Id).Select(s => s.Id).SingleAsync(Ct));
        var user = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == _alexHere.Id, Ct));
        return await AdminPageRefreshTests.OpenPage<OpenUsers>.RenderAsync(_test.App.Services, user, session);
    }

    /// <summary>The Users page as it is open in a browser, with reads that answer when the test says so.</summary>
    private sealed class OpenUsers : HomePort.Web.Components.Admin.UsersPage
    {
        public Dictionary<Guid, TaskCompletionSource<List<string>?>>? Held { get; set; }

        public Task Click(string username) => InvokeAsync(() => OpenShipAsync(_rows.Single(r => r.User.Username == username)));

        public TaskCompletionSource<Dictionary<string, string>>? HeldFields { get; set; }

        public Task Edit(string username) => InvokeAsync(() => EditAsync(_rows.Single(r => r.User.Username == username).User));

        private protected override Task<Dictionary<string, string>> ManagedFieldsOfAsync(int id) => HeldFields?.Task ?? base.ManagedFieldsOfAsync(id);

        // As the browser does it: the link, and then the list's own address again.
        public Task Follow(string username) => InvokeAsync(async () =>
        {
            PersonQuery = _rows.Single(r => r.User.Username == username).User.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            OnParametersSet();
            PersonQuery = null;
            await OnAfterRenderAsync(firstRender: false);
        });

        public Task WindowClosedAsync(int opened) => InvokeAsync(() => _card!.ClosedAsync(opened));

        public Task CloseAsync(Guid about) => CardClosedAsync(about.ToString("D"));

        private protected override Task<List<string>?> ShipGroupsOfAsync(Guid id) =>
            Held is null ? base.ShipGroupsOfAsync(id) : (Held[id] = new TaskCompletionSource<List<string>?>()).Task;
    }

    private const string WithConnect = """{"user":"/admin/users/{id}","group":"/admin/objects/{id}","apps/connect":"/admin/apps/connect"}""";

    [Fact]
    public async Task A_link_that_waits_for_its_card_shows_nowhere()
    {
        await FollowAsync();
        using var client = await ShipAdminAsync();

        await DockAsync(AllPages, held: "admin.group");
        Assert.DoesNotContain("Edit and members", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        Assert.Contains($"%2Fadmin%2Fusers%2F{_robin}", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);

        await DockAsync(AllPages, held: "admin.user");
        Assert.Contains("Edit and members", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        var users = await GetAsync(client, "/admin/users");
        Assert.DoesNotContain($"%2Fadmin%2Fusers%2F{_robin}", users, StringComparison.Ordinal);
        Assert.Contains("%2Fadmin%2Fnew%2Fuser", users, StringComparison.Ordinal);

        await DockAsync(AllPages, origin: "https://other.example.test", held: "admin.user");
        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.Empty(await DockManageLinks.FindAsync(scope.ServiceProvider, new CurrentUser(1, "caller", GroupLevels.Admin, null), (links, origin) => DockManage.Path(links.User, _robin, origin), null, Ct));
    }

    [Fact]
    public async Task A_group_opens_its_card_only_when_the_card_is_allowed()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await ShipAdminAsync();
        Assert.DoesNotContain("Show Family", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);

        await DockAsync(AllPages, surfaces: "admin.user admin.group");
        var page = await GetAsync(client, "/admin/groups");
        Assert.Contains("Show Family", page, StringComparison.Ordinal);
        // The window is there, closed; its frame only loads once the page has settled, and never one for each row.
        Assert.Contains("<dialog class=\"hp-ship-card\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dock-surface=\"admin.group\"", page, StringComparison.Ordinal);

        using var helpdesk = await SignInAsync(["helpdesk"]);
        Assert.DoesNotContain("Show Family", await GetAsync(helpdesk, "/admin/groups"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, GroupLevels.Admin, "admin", Docking.Granted, true)]
    [InlineData(true, GroupLevels.CoAdmin, "admin", Docking.Granted, true)]
    [InlineData(true, GroupLevels.Admin, "helpdesk", Docking.Granted, false)]
    [InlineData(true, GroupLevels.Admin, null, Docking.Granted, false)]
    [InlineData(false, GroupLevels.Admin, null, Docking.Granted, true)]
    [InlineData(false, GroupLevels.CoAdmin, null, Docking.Granted, true)]
    [InlineData(false, GroupLevels.CoAdmin, null, Docking.AdminsOnly, false)]
    [InlineData(false, GroupLevels.Admin, null, Docking.Off, false)]
    [InlineData(false, GroupLevels.Admin, null, Docking.Paused, false)]
    public async Task Connecting_an_app_is_offered_to_whoever_may_open_it(bool following, int level, string? role, Docking docking, bool offered)
    {
        await FollowAsync();
        await DockAsync(WithConnect, docking);
        using var client = await SignInAsync(role is null ? [] : [role], level);
        await SetAsync(following);

        var tabs = await GetAsync(client, "/admin/tabs");

        Assert.Equal(offered, tabs.Contains("/tab/SHIP?at=%2Fadmin%2Fapps%2Fconnect&amp;back=tabs", StringComparison.Ordinal));
        Assert.Equal(offered, tabs.Contains("Connect an app to SHIP", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GroupLevels.Admin, WithConnect, true)]
    [InlineData(GroupLevels.CoAdmin, WithConnect, true)]
    [InlineData(GroupLevels.User, WithConnect, false)]
    [InlineData(GroupLevels.Admin, null, false)]
    public async Task Any_docked_app_can_have_a_page_for_a_person_and_only_admins_get_the_link(int level, string? manage, bool offered)
    {
        await DockAsync(manage, origin: "https://other.example.test");
        await using var scope = _test.App.Services.CreateAsyncScope();
        var caller = new CurrentUser(1, "caller", level, null);

        var links = await DockManageLinks.FindAsync(scope.ServiceProvider, caller, (links, origin) => DockManage.Path(links.User, _robin, origin), null, Ct);

        Assert.Equal(offered ? [new DockManageLink("SHIP", new ShipLink($"/tab/SHIP?at=%2Fadmin%2Fusers%2F{_robin}", false))] : [], links);
    }

    [Fact]
    public async Task Not_docked_the_buttons_open_ships_own_address()
    {
        await FollowAsync();
        using var client = await ShipAdminAsync();
        await PagesKnownAsync();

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
        else
        {
            await PagesKnownAsync();
        }

        using var client = await ShipAdminAsync();

        var users = await GetAsync(client, "/admin/users");
        Assert.Contains("Edit the profile of robin", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Add user", users, StringComparison.Ordinal);
        var groups = await GetAsync(client, "/admin/groups");
        Assert.Contains("Family", groups, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit and members", groups, StringComparison.Ordinal);
        Assert.DoesNotContain("Add a group of people", groups, StringComparison.Ordinal);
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
        Assert.DoesNotContain("Edit the profile of", users, StringComparison.Ordinal);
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
        Assert.Contains("Edit the profile of robin", await GetAsync(admin, "/admin/users"), StringComparison.Ordinal);

        using var client = await SignInAsync(role is null ? [] : [role]);

        var users = await GetAsync(client, "/admin/users");
        Assert.Contains("robin", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit the profile of robin", users, StringComparison.Ordinal);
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
        Assert.DoesNotContain("Edit the profile of robin", users, StringComparison.Ordinal);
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
        Assert.DoesNotContain("Edit the profile of spare-key", users[0], StringComparison.Ordinal);
        Assert.Contains("Edit the profile of spare-key", users[1], StringComparison.Ordinal);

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
        foreach (var page in new[] { "/account", "/account/security" })
        {
            Assert.DoesNotContain("From SHIP", await GetAsync(client, page), StringComparison.Ordinal);
            Assert.DoesNotContain("SHIP's own page", System.Net.WebUtility.HtmlDecode(await GetAsync(client, page)), StringComparison.Ordinal);
        }

        // While SHIP's cards are on their way, the pages already say what HomePort knows.
        Assert.Contains("Getting the rest of your profile", await GetAsync(client, "/account"), StringComparison.Ordinal);
        Assert.Contains("Getting your password and sign-in details", await GetAsync(client, "/account/security"), StringComparison.Ordinal);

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
            foreach (var mark in new[] { "/tab/SHIP?at", "hp-ship-", "data-hp-ship", "Checking for changes", "in SHIP", "Groups of people", "View your full profile", "not-here" })
            {
                Assert.False(html.Contains(mark, StringComparison.Ordinal), $"{page}: {mark}");
            }
        }

        Assert.Contains("Add user", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Settings.AnyAsync(s => s.Name == ShipRoleSettings.Section, Ct)));
        Assert.False(await _test.App.Services.GetRequiredService<ShipRefresh>().RequestAsync(person: true));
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

        var first = refresh.RequestAsync(person: true);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // Changed after the first read started, so only the one after it is sure to see it.
        var later = Enumerable.Range(0, 20).Select(i => refresh.RequestAsync(person: i % 2 == 0)).ToList();
        goOn.Set();

        Assert.True(await first);
        Assert.All(await Task.WhenAll(later), Assert.True);
        Assert.Equal(2, updates);
    }

    [Fact]
    public async Task Pages_hear_of_every_read_that_worked_and_of_none_that_didnt()
    {
        await FollowAsync();
        var sync = _test.App.Services.GetRequiredService<ShipSync>();
        var worked = 0;
        sync.Worked += () => Interlocked.Increment(ref worked);

        Assert.True(await sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, worked);
        Feed.Instead = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.False(await sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, worked);
        Feed.Instead = null;
        Assert.True(await sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(2, worked);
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
        await DockAsync(AllPages);
        using var client = await ShipAdminAsync();
        await SetAsync(on);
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

    [Theory]
    [InlineData(GroupLevels.Admin, "admin", Docking.Granted, true)]
    [InlineData(GroupLevels.CoAdmin, "admin", Docking.Granted, true)]
    [InlineData(GroupLevels.Admin, "helpdesk", Docking.Granted, false)]
    [InlineData(GroupLevels.CoAdmin, null, Docking.Granted, false)]
    [InlineData(GroupLevels.User, "admin", Docking.Granted, false)]
    [InlineData(GroupLevels.Admin, "admin", Docking.None, false)]
    [InlineData(GroupLevels.Admin, "admin", Docking.WithoutChanges, false)]
    [InlineData(GroupLevels.CoAdmin, "admin", Docking.AdminsOnly, false)]
    [InlineData(GroupLevels.Admin, "admin", Docking.Off, false)]
    public async Task News_of_a_change_counts_only_from_somebody_with_ships_buttons_and_a_tab_that_may_send_it(int level, string? role, Docking docking, bool reads)
    {
        await FollowAsync();
        await DockAsync(AllPages, docking);
        using var client = await SignInAsync(role is null ? [] : [role], level);
        var refresh = _test.App.Services.GetRequiredService<ShipRefresh>();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refresh.Updated += () => read.TrySetResult();
        var before = Feed.Requests.Count;

        using var response = await client.PostAsJsonAsync(DockChanged.Path, new { app = FakeIdp.Issuer }, Ct);

        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        if (reads)
        {
            await read.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        Assert.Equal(reads, Feed.Requests.Count > before);
    }

    [Fact]
    public async Task While_ship_is_down_only_a_person_tries_before_the_next_read_is_due()
    {
        await FollowAsync();
        var refresh = _test.App.Services.GetRequiredService<ShipRefresh>();
        Feed.Instead = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        Assert.False(await refresh.RequestAsync(person: true));
        var asked = Feed.Requests.Count;

        Assert.False(await refresh.RequestAsync(person: false));
        Assert.Equal(asked, Feed.Requests.Count);

        // Somebody who comes back while a hint waits for its turn isn't left out with it.
        var hint = refresh.RequestAsync(person: false);
        Assert.False(await refresh.RequestAsync(person: true));
        Assert.False(await hint);
        Assert.True(Feed.Requests.Count > asked);

        asked = Feed.Requests.Count;
        _test.Time.Offset += TimeSpan.FromHours(1);
        Assert.False(await refresh.RequestAsync(person: false));
        Assert.True(Feed.Requests.Count > asked);
    }

    /// <summary>SHIP's people without an account, and its groups with their members, by who asks.</summary>
    [Theory]
    [InlineData(GroupLevels.Admin, "admin", true, true)]
    [InlineData(GroupLevels.Admin, "helpdesk", true, false)]
    [InlineData(GroupLevels.Admin, null, true, false)]
    [InlineData(GroupLevels.CoAdmin, "admin", true, true)]
    [InlineData(GroupLevels.CoAdmin, "helpdesk", false, false)]
    [InlineData(GroupLevels.CoAdmin, null, false, false)]
    public async Task Ships_directory_is_for_admins_and_for_co_admins_ship_calls_an_admin(int level, string? role, bool sees, bool buttons)
    {
        await FollowAsync();
        await DockAsync(AllPages);
        using var client = await SignInAsync(role is null ? [] : [role], level);

        var users = await GetAsync(client, "/admin/users");
        var groups = await GetAsync(client, "/admin/groups");

        Assert.Contains("robin", users, StringComparison.Ordinal);
        // Only whoever has no button for it is told where people are added.
        Assert.Equal(!buttons, users.Contains("New people are added in SHIP", StringComparison.Ordinal));
        Assert.Equal(!buttons, groups.Contains("Who is in a group is changed in SHIP", StringComparison.Ordinal));
        foreach (var mark in new[] { "not-here", "ship-without-account", "hp-ship-checking", $"data-hp-ship-row=\"{_robin}\"" })
        {
            Assert.Equal(sees, users.Contains(mark, StringComparison.Ordinal));
        }

        foreach (var mark in new[] { "Family", "2 people", "Groups of people", _family.ToString() })
        {
            Assert.Equal(sees, groups.Contains(mark, StringComparison.Ordinal));
        }

        Assert.Equal(buttons, users.Contains("Edit the profile of robin", StringComparison.Ordinal));
        Assert.Equal(buttons, groups.Contains("Edit and members", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.Admin, true)]
    public async Task Before_ship_said_who_somebody_is_only_an_admin_sees_its_directory(int level, bool sees)
    {
        await FollowAsync();
        await DockAsync(AllPages);
        await LevelAsync(level);
        using var client = await _test.SignedInClientAsync(_alexHere);

        Assert.Equal(sees, (await GetAsync(client, "/admin/users")).Contains("not-here", StringComparison.Ordinal));
        Assert.Equal(sees, (await GetAsync(client, "/admin/groups")).Contains("Family", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lower_levels_get_neither_list()
    {
        await FollowAsync();
        using var client = await SignInAsync(["admin"], GroupLevels.User);

        foreach (var page in new[] { "/admin/users", "/admin/groups" })
        {
            using var response = await client.GetAsync(new Uri(page, UriKind.Relative), Ct);
            Assert.NotEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("not-here", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(ShipAccess.None, await AccessAsync());
    }

    [Fact]
    public async Task A_role_that_cant_be_saved_never_stops_a_sign_in()
    {
        await FollowAsync();
        await DockAsync(AllPages);
        await LevelAsync(GroupLevels.CoAdmin);
        using (await SignInAsync(["admin"], GroupLevels.CoAdmin))
        {
            Assert.True((await AccessAsync()).SeesButtons);
        }

        // What was saved before says admin, and SHIP doesn't any more: that mustn't go on counting.
        _test.Saves.Before = data => data.Context!.ChangeTracker.Entries<SettingsSection>().Any(e => e.Entity.Name == ShipRoleSettings.Section)
            ? throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)
            : Task.CompletedTask;
        using var client = await SignInAsync([], GroupLevels.CoAdmin);

        var users = await GetAsync(client, "/admin/users");
        Assert.DoesNotContain("Edit the profile of robin", users, StringComparison.Ordinal);
        Assert.DoesNotContain("not-here", users, StringComparison.Ordinal);

        _test.Saves.Before = null;
        using var again = await SignInAsync(["admin"], GroupLevels.CoAdmin);
        Assert.Contains("Edit the profile of robin", await GetAsync(again, "/admin/users"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_another_ship_said_doesnt_count()
    {
        await FollowAsync();
        using var client = await SignInAsync(["admin"], GroupLevels.CoAdmin);
        Assert.Equal(new ShipAccess(true, true), await AccessAsync());

        await SetAsync(on: true, "https://other.example.test");
        Assert.Equal(new ShipAccess(null, false), await AccessAsync());

        // Its first answer takes the place of all the old ones.
        using var claims = System.Text.Json.JsonDocument.Parse("""{"ship_roles":["admin"]}""");
        var robin = await _test.WithDbAsync(db => db.Users.Where(u => u.Username == "robin").Select(u => u.Id).SingleAsync(Ct));
        await _test.App.Services.GetRequiredService<ShipRoles>().RememberAsync(robin, OidcPresets.Ship, OidcConnection.IdOf(new OidcProviderSettings()), "https://other.example.test", claims.RootElement, Ct);
        var saved = await _test.WithDbAsync(db => new SettingsStore(db, _test.Time).GetAsync<ShipRoleSettings>(ShipRoleSettings.Section, Ct));
        Assert.Equal("https://other.example.test", saved.Issuer);
        Assert.Equal([robin], saved.Admins.Keys);

        await SetAsync(on: true);
        Assert.Null((await AccessAsync()).KnownAdmin);
    }

    [Theory]
    [InlineData(Docking.AdminsOnly)]
    [InlineData(Docking.Off)]
    [InlineData(Docking.Paused)]
    public async Task A_docked_tab_somebody_cant_open_gives_no_buttons_and_isnt_asked_around(Docking docking)
    {
        await FollowAsync();
        await DockAsync(AllPages, docking);
        using var client = await SignInAsync(["admin"], GroupLevels.CoAdmin);
        await GetAsync(client, "/admin/users");

        var users = await GetAsync(client, "/admin/users");

        Assert.Contains("not-here", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit the profile of robin", users, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit and members", await GetAsync(client, "/admin/groups"), StringComparison.Ordinal);
        Assert.Empty(_ship.Requests);
        // Their own pages there are still theirs.
        Assert.Contains($"{FakeIdp.Issuer}/me?dock_standalone=1", await GetAsync(client, "/account"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nobody_waits_for_a_ship_that_hangs_and_its_pages_stay_known()
    {
        await FollowAsync();
        using var client = await ShipAdminAsync();
        var hang = new HangingShip();
        _test.DockApp = hang;

        // Nothing known yet: the list comes without buttons while SHIP is asked behind it.
        Assert.DoesNotContain("Edit the profile of robin", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        await hang.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var manifests = _test.App.Services.GetRequiredService<ShipManifests>();
        var learned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manifests.Updated += () => learned.TrySetResult();
        var shown = new ShipDock { Origin = FakeIdp.Issuer };
        Assert.False(manifests.IsNewer(shown));
        hang.Answer.SetResult(Manifest(AllPages));
        await learned.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(manifests.IsNewer(shown));
        Assert.Contains("Edit the profile of robin", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);

        // Much later it hangs again, and then fails. What it said before still holds, and it isn't asked for each page.
        hang.Reset();
        _test.Time.Offset += TimeSpan.FromMinutes(11);
        Assert.Contains("Edit the profile of robin", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        await hang.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Contains("Edit the profile of robin", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
        Assert.Equal(1, hang.Count);
        hang.Answer.SetResult("not json");
        Assert.Contains("Edit the profile of robin", await GetAsync(client, "/admin/users"), StringComparison.Ordinal);
    }

    // Answers with a manifest once the test says which.
    private sealed class HangingShip : HttpMessageHandler
    {
        private int _count;

        public int Count => _count;

        public TaskCompletionSource Asked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> Answer { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset() => (Asked, Answer, _count) = (new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously), 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            Asked.TrySetResult();
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(await Answer.Task.WaitAsync(cancellationToken), System.Text.Encoding.UTF8, "application/json") };
        }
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
            { "account.profile": { "path": "/dock/surface/profile" }, "account.security": { "path": "/dock/surface/security" }, "admin.user": { "path": "/dock/surface/user" }, "admin.group": { "path": "/dock/surface/group" } }
            """);
        if (manage is not null)
        {
            node["manage"] = JsonNode.Parse(manage);
        }

        return node.ToJsonString();
    }

    /// <summary>How SHIP is docked. By default everybody signed in can open its tab, and it may tell about changes.</summary>
    public enum Docking
    {
        Granted,
        None,
        WithoutChanges,
        AdminsOnly,
        Off,
        Paused,
    }

    private Task<bool> DockAsync(string? manage, Docking docking) =>
        docking == Docking.None ? Task.FromResult(false) : DockAsync(manage, "account.profile account.security admin.user", FakeIdp.Issuer, docking);

    private Task<bool> DockAsync(string? manage, string surfaces = "account.profile account.security admin.user", string origin = FakeIdp.Issuer, Docking docking = Docking.Granted, string held = "") => _test.WithDbAsync(async db =>
    {
        db.Tabs.RemoveRange(db.Tabs.Where(t => t.Name == "SHIP"));
        var tab = new Tab { Name = "SHIP", Url = origin + "/", Image = "dashboard-icons::ship", Enabled = docking != Docking.Off, GroupId = docking == Docking.AdminsOnly ? GroupLevels.Admin : GroupLevels.User, Type = TabType.Iframe };
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(Ct);
        var apps = new DockApps();
        apps.Apps[tab.Id] = new DockApp { Origin = origin, Manifest = Manifest(manage), Grants = "theme navigate surfaces" + (docking == Docking.WithoutChanges ? null : " changes"), Surfaces = surfaces, HeldLinks = held, GatedChanged = docking == Docking.Paused };
        await new SettingsStore(db, TimeProvider.System).SaveAsync(DockApps.Section, apps, Ct);
        return true;
    });

    private async Task FollowAsync()
    {
        await SetAsync(on: true);
        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
    }

    // A SHIP that isn't docked is asked behind the page, so the first page can be without its buttons.
    private async Task PagesKnownAsync()
    {
        var manifests = _test.App.Services.GetRequiredService<ShipManifests>();
        for (var i = 0; manifests.Get(new Uri(FakeIdp.Issuer), new Uri("https://home.example.test/")) is null; i++)
        {
            Assert.True(i < 600, "SHIP was never asked");
            await Task.Delay(50, Ct);
        }
    }

    private Task<ShipAccess> AccessAsync() => _test.WithDbAsync(db => _test.App.Services.GetRequiredService<ShipRoles>().AccessAsync(db, _alexHere.Id, Ct));

    private Task<int> LevelAsync(int level) => _test.WithDbAsync(db => db.Users.Where(u => u.Id == _alexHere.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, level), Ct));

    private Task<bool> SetAsync(bool on, string issuer = FakeIdp.Issuer) => _test.WithDbAsync(async db =>
    {
        await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = on, Issuer = issuer }, Ct);
        return true;
    });

    private Task<HttpClient> ShipAdminAsync() => SignInAsync(["admin"]);

    // Alex, a HomePort Admin unless said otherwise, through SHIP's own sign-in.
    private async Task<HttpClient> SignInAsync(string[] shipRoles, int level = GroupLevels.Admin)
    {
        await LevelAsync(level);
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
