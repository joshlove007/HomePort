using System.Net;
using System.Net.Sockets;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Admin;
using HomePort.Web.Https;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace HomePort.Tests;

/// <summary>What an open admin page (<see cref="AdminPage"/>) shows after a change was saved or refused.</summary>
public sealed class AdminPageRefreshTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminPageRefreshTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_change_saved_from_a_dialog_draws_the_list_behind_it_again()
    {
        await using var open = await OpenAsync("refresh-saved");

        // A dialog's Save calls the page's method directly: no event of the page itself, so nothing else draws it again.
        var error = await open.RunAsync(page => page.AddAsync("From a dialog"));

        Assert.Null(error);
        Assert.Contains("[From a dialog]", await open.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_refused_after_signing_out_reads_nothing_new_and_offers_to_sign_in()
    {
        await using var open = await OpenAsync("refresh-refused");
        await _factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, open.User.Id, DateTime.UtcNow, Ct));
        await AddCategoryAsync("Added after signing out");

        var error = await open.RunAsync(page => page.AddAsync("Never saved"));

        Assert.Equal(AdminError.NotAuthorized, error);
        var html = await open.HtmlAsync();
        Assert.DoesNotContain("Never saved", html, StringComparison.Ordinal);
        // The count is the key of the controls that save at once, so they're made again with what is saved.
        Assert.Contains("refusals: 1", html, StringComparison.Ordinal);
        // The page goes back to what it had; a caller who may no longer administer isn't shown anything newer.
        Assert.Contains("loads: 1 last reads: 1", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Added after signing out", html, StringComparison.Ordinal);
        var toast = Assert.Single(open.Snackbar.ShownSnackbars);
        Assert.Equal(AdminPage.SignedOutMessage, toast.Message);

        // A page's own words for "not allowed" get the same way back.
        open.Snackbar.Clear();
        await open.RunAsync(page => page.ShowAsync(new AdminError(403, "Only Admins can do this.")));
        Assert.Equal(AdminPage.SignedOutMessage, Assert.Single(open.Snackbar.ShownSnackbars).Message);
    }

    [Fact]
    public async Task A_change_refused_after_a_demotion_reads_nothing_new()
    {
        await using var open = await OpenAsync("refresh-demoted");
        await _factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == open.User.Id, Ct)).GroupId = GroupLevels.User;
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(AdminError.NotAuthorized, await open.RunAsync(page => page.AddAsync("Never saved")));

        Assert.Contains("refusals: 1 loads: 1 last reads: 1", await open.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bookmarks_shows_what_is_saved_after_a_database_error()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.BookmarkCategories.Add(new BookmarkCategory { Name = "Links", CategoryId = 1, IsDefault = true });
            db.Bookmarks.Add(new Bookmark { Name = "Router", Url = "https://router.example.test", CategoryId = 1, Enabled = true, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await using var open = await OpenAsync<BookmarksPage>("refresh-bookmarks");
        await _factory.UpdateAsync(async db =>
        {
            db.Bookmarks.Add(new Bookmark { Name = "Added elsewhere", Url = "https://other.example.test", CategoryId = 1, Enabled = true, GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse_bookmarks BEFORE UPDATE ON Bookmarks BEGIN SELECT RAISE(ABORT, 'disk trouble'); END", Ct);
        });

        await open.RunAsync(async page =>
        {
            await page.SwitchOffAsync(await _factory.QueryAsync(db => db.Bookmarks.AsNoTracking().SingleAsync(b => b.Name == "Router", Ct)));
            return null;
        });

        Assert.Equal("That didn't work. Reload the page and try again.", Assert.Single(open.Snackbar.ShownSnackbars).Message);
        // The count above the list: without a browser the drop zones themselves don't draw a second time.
        Assert.Contains("2 bookmark(s)", await open.HtmlAsync(), StringComparison.Ordinal);
        // The switch is made again, so it doesn't stay where it was put.
        Assert.Equal(1, open.Page.RefusalCount);
        Assert.True(await _factory.QueryAsync(db => db.Bookmarks.Where(b => b.Name == "Router").Select(b => b.Enabled).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_change_refused_for_another_reason_says_that_reason()
    {
        await using var open = await OpenAsync("refresh-reason");

        await open.RunAsync(page => page.RefuseAsync(AdminError.Invalid("name")));
        await open.RunAsync(page => page.RefuseAsync(AdminError.NotAuthorized));

        // Still signed in as a co-admin, so signing in again wouldn't help.
        Assert.Equal(["name is invalid", AdminError.NotAuthorized.Message], open.Snackbar.ShownSnackbars.Select(s => s.Message));
        Assert.Contains("refusals: 2 loads: 3 last reads: 0", await open.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_homeport_connects_to_names_dockers_gateway_in_the_list()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "films.example.com", BackendUrl = "http://nas.example.com:7878", MinGroupId = GroupLevels.User, Enabled = true });
            await db.SaveChangesAsync(Ct);
        });
        var (server, gateway) = (IPAddress.Parse("192.168.1.10"), IPAddress.Parse("10.250.80.1"));
        var networks = _factory.Services.GetRequiredService<HostNetworks>();
        networks.Read = () => new NetworkFacts(
            [(IPAddress.Parse("192.168.1.250"), IPNetwork.Parse("192.168.1.0/24")), (IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24"))],
            [IPAddress.Parse("192.168.1.1")], Container: true);
        networks.Refresh();
        var outgoing = _factory.Services.GetRequiredService<OutgoingCheck>();
        outgoing.Resolve = (_, _) => Task.FromResult<IPAddress[]>([server]);
        var answers = new[] { server, gateway };
        outgoing.Connect = (addresses, _, _) => addresses.Any(answers.Contains) ? Task.CompletedTask : Task.FromException(new SocketException((int)SocketError.ConnectionRefused));

        await using var open = await OpenAsync<HttpsPage>("refresh-https", GroupLevels.Admin);
        async Task<string> CheckAsync(string typed)
        {
            await open.RunAsync(async page =>
            {
                await page.CheckAsync(typed);
                return null;
            });
            var html = WebUtility.HtmlDecode(await open.HtmlAsync());
            return html[html.IndexOf("hp-https-outgoing-result", StringComparison.Ordinal)..];
        }

        var found = await CheckAsync("192.168.1.10");
        Assert.Contains("It also answers at 10.250.80.1.", found, StringComparison.Ordinal);
        Assert.Contains("Docker's gateway: 10.250.80.1", found, StringComparison.Ordinal);
        Assert.Contains("\"nas.example.com:10.250.80.1\"", found, StringComparison.Ordinal);
        Assert.DoesNotContain("report.", found, StringComparison.Ordinal);

        answers = [server];
        var none = await CheckAsync("192.168.1.10");
        Assert.Contains("can't tell which address is Docker's gateway", none, StringComparison.Ordinal);
        Assert.Contains("It tried 10.250.80.1,", none, StringComparison.Ordinal);

        (server, answers) = (IPAddress.Parse("192.168.2.10"), [IPAddress.Parse("192.168.2.10"), IPAddress.Parse("192.168.1.1")]);
        var elsewhere = await CheckAsync("192.168.2.10");
        Assert.Contains("None of the server's addresses you gave is in a network of this container", elsewhere, StringComparison.Ordinal);
        Assert.DoesNotContain("extra_hosts", elsewhere, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost/", "/signin")]
    [InlineData("http://localhost/admin/tabs?edit=3", "/signin?rd=%2Fadmin%2Ftabs%3Fedit%3D3")]
    public void Signing_in_again_comes_back_to_the_same_page(string page, string expected) =>
        Assert.Equal(expected, AuthSetup.SignInUrl(new TestNavigation(page)));

    private Task AddCategoryAsync(string name) => _factory.UpdateAsync(async db =>
    {
        db.Categories.Add(new Category { Name = name, CategoryId = 901 });
        await db.SaveChangesAsync(Ct);
    });

    [Fact]
    public async Task A_link_to_somebody_deleted_elsewhere_opens_nobody()
    {
        var gone = await _factory.AddUserAsync("refresh-gone", GroupLevels.User);
        var stays = await _factory.AddUserAsync("refresh-stays", GroupLevels.User);
        await using var open = await OpenAsync<PeoplePage>("refresh-people");
        var shown = 0;
        IDialogReference? last = null;
        open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            shown++;
            last = dialog;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == gone.Id).ExecuteDeleteAsync(Ct));

        await open.RunAsync(page => page.FollowAsync(gone.Id));
        Assert.Equal(0, shown);
        Assert.Equal("That person isn't in this list.", Assert.Single(open.Snackbar.ShownSnackbars).Message);

        await open.RunAsync(page => page.FollowAsync(stays.Id));
        Assert.Equal(1, shown);
        last!.Dismiss(DialogResult.Cancel());

        // A second link while the first one's list is still being read: only the last one's person.
        await open.RunAsync(page =>
        {
            page.Meanwhile = () => page.FollowAsync(stays.Id);
            return page.FollowAsync(open.User.Id);
        });
        Assert.Equal(2, shown);
    }

    /// <summary>A double-click is two clicks, and the second comes when the first one's window is there but not drawn yet.</summary>
    [Fact]
    public async Task Clicking_a_person_twice_opens_one_editor()
    {
        var one = await _factory.AddUserAsync("refresh-twice", GroupLevels.User);
        var other = await _factory.AddUserAsync("refresh-other", GroupLevels.User);
        await using var open = await OpenAsync<PeoplePage>("refresh-clicks");
        var shown = new List<IDialogReference>();
        open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            shown.Add(dialog);
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };

        await open.RunAsync(page => page.ClickAsync(one.Id));
        await open.RunAsync(page => page.ClickAsync(one.Id));
        Assert.Single(shown);

        // Somebody else clicked right after: theirs, as with SHIP's window.
        await open.RunAsync(page => page.ClickAsync(other.Id));
        Assert.Equal(2, shown.Count);
    }

    [Theory]
    [InlineData("people", "link", GroupLevels.Admin, GroupLevels.Admin)]
    [InlineData("people", "link", GroupLevels.Admin, GroupLevels.CoAdmin)]
    [InlineData("people", "link", GroupLevels.CoAdmin, GroupLevels.User)]
    [InlineData("people", "link", GroupLevels.CoAdmin, GroupLevels.Admin)]
    [InlineData("people", "row", GroupLevels.Admin, GroupLevels.Admin)]
    [InlineData("people", "row", GroupLevels.Admin, GroupLevels.CoAdmin)]
    [InlineData("people", "row", GroupLevels.CoAdmin, GroupLevels.User)]
    [InlineData("tabs", "link", GroupLevels.Admin, GroupLevels.Admin)]
    [InlineData("tabs", "link", GroupLevels.Admin, GroupLevels.CoAdmin)]
    [InlineData("tabs", "link", GroupLevels.CoAdmin, GroupLevels.User)]
    [InlineData("tabs", "row", GroupLevels.Admin, GroupLevels.Admin)]
    [InlineData("tabs", "row", GroupLevels.Admin, GroupLevels.CoAdmin)]
    [InlineData("tabs", "row", GroupLevels.CoAdmin, GroupLevels.User)]
    public async Task With_another_level_than_the_page_was_opened_with_nothing_opens_and_nothing_is_read(string page, string way, int level, int becomes)
    {
        var name = $"{page}-{way}-{level}-{becomes}";
        var target = await _factory.AddUserAsync($"refresh-target-{name}", GroupLevels.User);
        var tab = await _factory.QueryAsync(async db =>
        {
            var added = new Tab { Name = $"Linked {name}", Url = "https://app.example.test", Type = TabType.Iframe, Enabled = true };
            db.Tabs.Add(added);
            await db.SaveChangesAsync(Ct);
            return added;
        });
        if (page == "people")
        {
            await CheckAsync<PeoplePage>(p => way == "link" ? p.FollowAsync(target.Id) : p.ClickAsync(target.Id), p => p.Reads);
        }
        else
        {
            await CheckAsync<TabListPage>(p => way == "link" ? p.FollowAsync(tab.Id) : p.ClickAsync(tab), p => p.Reads);
        }

        async Task CheckAsync<T>(Func<T, Task<AdminError?>> follow, Func<T, int> reads)
            where T : AdminPage
        {
            await using var open = await OpenAsync<T>($"refresh-rights-{name}", level);
            var shown = 0;
            IDialogReference? last = null;
            open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
            {
                shown++;
                last = dialog;
                dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
                return Task.CompletedTask;
            };
            await open.RunAsync(follow);
            Assert.Equal(1, shown);
            last!.Dismiss(DialogResult.Cancel());
            var before = reads(open.Page);
            await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == open.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, becomes), Ct));

            await open.RunAsync(follow);

            if (becomes == level)
            {
                Assert.Equal(2, shown);
                Assert.Empty(open.Snackbar.ShownSnackbars);
                return;
            }

            Assert.Equal((1, before), (shown, reads(open.Page)));
            Assert.Equal(becomes == GroupLevels.User ? AdminPage.SignedOutMessage : AdminPage.ChangedMessage, Assert.Single(open.Snackbar.ShownSnackbars).Message);
        }
    }

    /// <summary>A change a Co-Admin may make too: it's saved, and the page doesn't read again what it showed the Admin.</summary>
    [Fact]
    public async Task A_change_saved_with_another_level_reads_nothing_new()
    {
        await using var open = await OpenAsync<ListPage>("refresh-saved-changed", GroupLevels.Admin);
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == open.User.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));

        Assert.Null(await open.RunAsync(page => page.AddAsync("Saved as a Co-Admin", 950)));

        Assert.Contains("loads: 1 ", await open.HtmlAsync(), StringComparison.Ordinal);
        Assert.Contains(open.Snackbar.ShownSnackbars, s => s.Message == AdminPage.ChangedMessage);
    }

    /// <summary>Going from one admin page to another keeps the connection, and with it who they were when it began.</summary>
    [Theory]
    [InlineData(GroupLevels.Admin, GroupLevels.Admin, null)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.CoAdmin, null)]
    [InlineData(GroupLevels.Admin, GroupLevels.CoAdmin, AdminPage.ChangedMessage)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.Admin, AdminPage.ChangedMessage)]
    [InlineData(GroupLevels.Admin, GroupLevels.User, AdminGate.GoneMessage)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.User, AdminGate.GoneMessage)]
    [InlineData(GroupLevels.Admin, null, AdminGate.GoneMessage)]
    public async Task A_page_opened_on_an_older_connection_reads_nothing_for_another_level(int was, int? now, string? says)
    {
        var user = await _factory.AddUserAsync($"refresh-moved-{was}-{now}", was);
        using var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));
        await _factory.UpdateAsync(db => now is { } level
            ? db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, level), Ct)
            : db.Sessions.Where(s => s.UserId == user.Id).ExecuteDeleteAsync(Ct));

        await CheckAsync<PeoplePage>(page => page.Reads);
        await CheckAsync<TabListPage>(page => page.Reads);
        if (was == GroupLevels.Admin)
        {
            await CheckAsync<TokensPage>(page => page.Reads);
        }

        async Task CheckAsync<T>(Func<T, int> reads)
            where T : AdminPage
        {
            await using (var open = await OpenPage<T>.RenderAsync(_factory.Services, user, session.Id))
            {
                Assert.Equal(says is null ? 1 : 0, reads(open.Page));
            }

            // In the layout the page isn't even made.
            await using var gated = await OpenPage<T>.RenderAsync(_factory.Services, user, session.Id, gated: true);
            Assert.Equal(says is null, gated.Page is not null);
            if (says is not null)
            {
                Assert.Contains(says, System.Net.WebUtility.HtmlDecode(await gated.HtmlAsync()), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>A database that can't answer says nothing about somebody's rights.</summary>
    [Fact]
    public async Task A_check_that_fails_shows_no_page_and_says_to_try_again()
    {
        var user = await _factory.AddUserAsync("refresh-check-fails", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));
        var scopes = new FailingScopes(_factory.Services.GetRequiredService<IServiceScopeFactory>()) { Fails = true };

        await using var open = await OpenPage<PeoplePage>.RenderAsync(_factory.Services, user, session.Id, gated: true, scopes);

        Assert.Null(open.Page);
        var html = System.Net.WebUtility.HtmlDecode(await open.HtmlAsync());
        Assert.Contains(AdminGate.FailedMessage, html, StringComparison.Ordinal);
        Assert.Contains("Try again", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign in again", html, StringComparison.Ordinal);

        scopes.Fails = false;
        await open.TryAgainAsync();
        Assert.Equal(1, open.Page!.Reads);
    }

    private sealed class FailingScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public bool Fails { get; set; }

        public IServiceScope CreateScope() => Fails ? throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5) : inner.CreateScope();
    }

    private sealed class TokensPage : ApiTokensPage
    {
        public int Reads { get; private set; }

        private protected override Task LoadAsync()
        {
            Reads++;
            return base.LoadAsync();
        }
    }

    /// <summary>Two quick clicks on tabs, and then one whose page is left, and come back to, before its editor is read.</summary>
    [Fact]
    public async Task Only_the_tab_clicked_last_opens_and_none_once_the_page_was_left()
    {
        var (first, second) = await _factory.QueryAsync(async db =>
        {
            var (a, b) = (new Tab { Name = "Clicked first", Url = "https://a.example.test", Type = TabType.Iframe }, new Tab { Name = "Clicked second", Url = "https://b.example.test", Type = TabType.Iframe });
            db.Tabs.AddRange(a, b);
            await db.SaveChangesAsync(Ct);
            return (a, b);
        });
        await using var open = await OpenAsync<TabListPage>("refresh-quick-tabs", GroupLevels.Admin);
        var shown = 0;
        open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            shown++;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };
        open.Page.Held = [];

        var clicks = (open.RunAsync(page => page.ClickAsync(first)), open.RunAsync(page => page.ClickAsync(second)));
        open.Page.Held[second.Id].SetResult(second);
        await clicks.Item2;
        Assert.Equal(1, shown);
        open.Page.Held[first.Id].SetResult(first);
        await clicks.Item1;
        Assert.Equal(1, shown);

        var left = open.RunAsync(page => page.ClickAsync(first));
        await open.GoToAsync("http://localhost/admin/users");
        await open.GoToAsync("http://localhost/admin/tabs");
        open.Page.Held[first.Id].SetResult(first);
        await left;
        Assert.Equal(1, shown);

        // Another query is still the same page.
        var stayed = open.RunAsync(page => page.ClickAsync(first));
        await open.GoToAsync("http://localhost/admin/tabs?other=1");
        open.Page.Held[first.Id].SetResult(first);
        await stayed;
        Assert.Equal(2, shown);
    }

    [Fact]
    public async Task Nobody_opens_once_the_users_page_was_left()
    {
        await using var open = await OpenAsync<PeoplePage>("refresh-left-users", GroupLevels.Admin);
        var shown = 0;
        open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            shown++;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };
        var held = open.Page.HeldFields = new TaskCompletionSource<Dictionary<string, string>>();

        var left = open.RunAsync(page => page.ClickAsync(open.User.Id));
        await open.GoToAsync("http://localhost/admin/tabs");
        await open.GoToAsync("http://localhost/admin/users");
        held.SetResult([]);
        await left;
        Assert.Equal(0, shown);

        open.Page.HeldFields = null;
        await open.RunAsync(page => page.ClickAsync(open.User.Id));
        Assert.Equal(1, shown);
    }

    private sealed class TabListPage : TabsPage
    {
        public Dictionary<int, TaskCompletionSource<Tab?>>? Held { get; set; }

        private protected override Task<Tab?> CopyOfAsync(int id) =>
            Held is null ? base.CopyOfAsync(id) : (Held[id] = new TaskCompletionSource<Tab?>()).Task;

        public int Reads { get; private set; }

        private protected override Task LoadAsync()
        {
            Reads++;
            return base.LoadAsync();
        }

        public async Task<AdminError?> ClickAsync(Tab tab)
        {
            await EditAsync(tab);
            return null;
        }

        public async Task<AdminError?> FollowAsync(int id)
        {
            EditQuery = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            OnParametersSet();
            EditQuery = null;
            await OnAfterRenderAsync(firstRender: false);
            return null;
        }
    }

    private sealed class PeoplePage : UsersPage
    {
        public int Reads { get; private set; }

        public TaskCompletionSource<Dictionary<string, string>>? HeldFields { get; set; }

        private protected override Task<Dictionary<string, string>> ManagedFieldsOfAsync(int id) => HeldFields?.Task ?? base.ManagedFieldsOfAsync(id);

        /// <summary>Happens once, during the next read.</summary>
        public Func<Task>? Meanwhile { get; set; }

        private protected override async Task LoadAsync()
        {
            Reads++;
            if (Meanwhile is { } happens)
            {
                Meanwhile = null;
                await happens();
            }

            await base.LoadAsync();
        }

        public async Task<AdminError?> ClickAsync(int id)
        {
            await OpenAsync(new TableRowClickEventArgs<UserRow>(new MouseEventArgs(), null!, _rows.Single(r => r.User.Id == id)));
            return null;
        }

        // As the browser does it: the link, and then the list's own address again.
        public async Task<AdminError?> FollowAsync(int id)
        {
            PersonQuery = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            OnParametersSet();
            PersonQuery = null;
            await OnAfterRenderAsync(firstRender: false);
            return null;
        }
    }

    private Task<OpenPage<ListPage>> OpenAsync(string username) => OpenAsync<ListPage>(username);

    private async Task<OpenPage<T>> OpenAsync<T>(string username, int group = GroupLevels.CoAdmin)
        where T : AdminPage
    {
        var user = await _factory.AddUserAsync(username, group);
        using var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));
        return await OpenPage<T>.RenderAsync(_factory.Services, user, session.Id);
    }

    /// <summary>A list page as the admin ones are: it shows what its last load read.</summary>
    private sealed class ListPage : AdminPage
    {
        private List<string> _names = [];
        private int _loads;
        private int _lastReads;

        private protected override bool ReloadsWhenRefused => true;

        private protected override async Task LoadAsync()
        {
            _names = await ReadAsync(db => db.Categories.OrderBy(c => c.Id).Select(c => c.Name).ToListAsync(Ct));
            _loads++;
        }

        private protected override void ShowLastRead() => _lastReads++;

        public Task<AdminError?> AddAsync(string name, int id = 900) => ChangeAsync(async (db, _) =>
        {
            db.Categories.Add(new Category { Name = name, CategoryId = id });
            await db.SaveChangesAsync(Ct);
            return null;
        }, "Added");

        public Task<AdminError?> RefuseAsync(AdminError error) => ChangeAsync((_, _) => Task.FromResult<AdminError?>(error), "Never");

        public async Task<AdminError?> ShowAsync(AdminError error)
        {
            await ShowRefusalAsync(error);
            return error;
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{string.Concat(_names.Select(name => $"[{name}]"))} refusals: {Refusals} loads: {_loads} last reads: {_lastReads}");
    }

    private sealed class BookmarksPage : BookmarksAdminPage
    {
        public int RefusalCount => Refusals;

        public Task SwitchOffAsync(Bookmark bookmark) => SetEnabledAsync(bookmark, enabled: false);
    }

#pragma warning disable BL0006 // Renderer is meant for frameworks; these tests only draw a page with it.
    /// <summary>Draws interactive pages in place, which <see cref="HtmlRenderer"/> refuses to do.</summary>
    internal sealed class PageRenderer(IServiceProvider services) : StaticHtmlRenderer(services, NullLoggerFactory.Instance)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);
    }

    internal sealed class OpenPage<T> : IAsyncDisposable
        where T : AdminPage
    {
        private readonly AsyncServiceScope _scope;
        private readonly PageRenderer _renderer;
        private Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent _root;
        private TestGate? _gate;

        private OpenPage(IServiceProvider services, User user)
        {
            _scope = services.CreateAsyncScope();
            User = user;
            ((IHostEnvironmentNavigationManager)_scope.ServiceProvider.GetRequiredService<NavigationManager>()).Initialize("http://localhost/", "http://localhost/admin/tabs");
            Snackbar = _scope.ServiceProvider.GetRequiredService<ISnackbar>();
            _renderer = new PageRenderer(_scope.ServiceProvider);
        }

        public T Page { get; private set; } = default!;

        public User User { get; }

        public ISnackbar Snackbar { get; }

        public IServiceProvider Services => _scope.ServiceProvider;

        /// <summary><paramref name="gated"/> puts it in an <see cref="AdminGate"/>, as the layout does.</summary>
        public static async Task<OpenPage<T>> RenderAsync(IServiceProvider services, User user, string sessionId, bool gated = false, IServiceScopeFactory? gateScopes = null)
        {
            var open = new OpenPage<T>(services, user);
            var caller = Sessions.CreatePrincipal(user.Id, user.Username, user.GroupId, sessionId);
            RenderFragment page = builder =>
            {
                builder.OpenComponent<T>(0);
                builder.AddComponentReferenceCapture(1, instance => open.Page = (T)instance);
                builder.CloseComponent();
            };
            if (gated)
            {
                var inside = page;
                page = builder =>
                {
                    builder.OpenComponent<TestGate>(0);
                    builder.AddComponentParameter(1, nameof(AdminGate.ChildContent), inside);
                    builder.AddComponentParameter(2, nameof(TestGate.CheckScopes), gateScopes);
                    builder.AddComponentReferenceCapture(3, instance => open._gate = (TestGate)instance);
                    builder.CloseComponent();
                };
            }

            open._root = await open._renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = open._renderer.BeginRenderingComponent(typeof(CascadingValue<Task<AuthenticationState>>), ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = Task.FromResult(new AuthenticationState(caller)),
                    ["ChildContent"] = page,
                }));
                await root.QuiescenceTask;
                return root;
            });
            return open;
        }

        /// <summary>The address changes, as the browser would tell the page.</summary>
        public Task GoToAsync(string address) => _renderer.Dispatcher.InvokeAsync(() =>
        {
            var navigation = Services.GetRequiredService<NavigationManager>();
            typeof(NavigationManager).GetProperty(nameof(NavigationManager.Uri))!.SetValue(navigation, address);
            typeof(NavigationManager).GetMethod("NotifyLocationChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(bool)])!
                .Invoke(navigation, [true]);
        });

        public Task TryAgainAsync() => _renderer.Dispatcher.InvokeAsync(_gate!.TryAgainAsync);

        public Task<AdminError?> RunAsync(Func<T, Task<AdminError?>> action) => _renderer.Dispatcher.InvokeAsync(() => action(Page));

        public Task<string> HtmlAsync() => _renderer.Dispatcher.InvokeAsync(_root.ToHtmlString);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _scope.DisposeAsync();
        }
    }
#pragma warning restore BL0006

    private sealed class TestGate : AdminGate
    {
        [Parameter]
        public IServiceScopeFactory? CheckScopes { get; set; }

        private protected override IServiceScopeFactory ScopesToCheck => CheckScopes ?? base.ScopesToCheck;

        public async Task TryAgainAsync()
        {
            await CheckAsync();
            StateHasChanged();
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation(string page) => Initialize("http://localhost/", page);
    }
}
