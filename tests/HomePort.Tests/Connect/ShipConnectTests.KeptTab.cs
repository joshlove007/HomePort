using System.Net;
using HomePort.Data;
using HomePort.Tests.Oidc;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace HomePort.Tests.Connect;

/// <summary>SHIP's sign-in details name SHIP after the exchange, and another address or none at a later try.</summary>
public sealed partial class ShipConnectTests
{
    /// <summary>Docked on the word of the right SHIP, whose sign-in details weren't complete.</summary>
    private async Task<ShipConnectAttempt> HalfDoneAsync(Admin admin)
    {
        _ship.During = () =>
        {
            _ship.SignInDetails = _ => Details(FakeShip.Origin, "token_endpoint");
            return Task.CompletedTask;
        };
        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        Assert.True(await DockedAsync());
        Assert.Null(attempt.Ended);
        Assert.Null(attempt.RemovableTab);
        return attempt;
    }

    private async Task<ShipConnectAttempt> KeptAsync(Admin admin, string? issuer = "https://other.example.test")
    {
        var attempt = await HalfDoneAsync(admin);
        _ship.SignInDetails = _ => Details(issuer, "");
        await RunAsync(attempt);
        Assert.NotNull(attempt.Ended);
        return attempt;
    }

    private Task<Tab> ShipTabAsync() => _app.WithDbAsync(db => db.Tabs.AsNoTracking().SingleAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct));

    private Task<int> DeletedAsync() => _app.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "tab.delete", Ct));

    [Theory]
    [InlineData(null)]
    [InlineData("https://other.example.test")]
    public async Task Another_issuer_after_the_docking_keeps_only_the_tab_and_is_audited_once(string? issuer)
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin, issuer);

        await RunAsync(attempt);
        await RunAsync(attempt);

        await NothingSavedAsync();
        Assert.Null((await ProviderAsync()).ConnectedShip);
        Assert.Null(attempt.Registration);
        Assert.False(attempt.Open);
        Assert.Contains("HomePort kept it", attempt.Ended, StringComparison.Ordinal);
        Assert.True(await DockedAsync());
        Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.OtherIssuerAction);
        Assert.Single(_ship.Exchanges);
        Assert.Contains("data-hp-connect-remove-tab", await PageAsync(admin, attempt, (_, _) => Task.CompletedTask), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_ship_said_about_everything_in_homeport_isnt_counted_after_that_end()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);

        Assert.True(attempt.AsksFullApp);
        Assert.Null(attempt.FullApp);
        Assert.DoesNotContain("Everything works inside HomePort", await PageAsync(admin, attempt, (_, _) => Task.CompletedTask), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_removes_the_tab_that_was_added_in_one_click()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);
        await _app.WithDbAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Notes", Url = "https://notes.example.test/" });
            return await db.SaveChangesAsync(Ct);
        });

        var html = await PageAsync(admin, attempt, async (page, answer) =>
        {
            // Asked as under Tabs: no first, then yes.
            answer(false);
            await page.RemoveTabAsync(attempt);
            Assert.True(await DockedAsync());
            answer(true);
            await page.RemoveTabAsync(attempt);
        });

        Assert.Contains("data-hp-connect-tab-removed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-connect-remove-tab", html, StringComparison.Ordinal);
        Assert.False(await DockedAsync());
        Assert.Equal(["Notes"], await _app.WithDbAsync(db => db.Tabs.Where(t => t.Name == "Notes" || t.Url!.StartsWith(FakeShip.Origin)).Select(t => t.Name).ToListAsync(Ct)));
        Assert.Equal(1, await DeletedAsync());
    }

    [Fact]
    public async Task Two_browser_tabs_remove_it_once()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);

        var html = await PageAsync(admin, attempt, async (_, _) =>
        {
            var errors = await Task.WhenAll(Connect.RemoveTabAsync(admin.User, attempt.Id), Connect.RemoveTabAsync(admin.User, attempt.Id));
            Assert.Single(errors, e => e is null);
        });

        Assert.Contains("data-hp-connect-tab-removed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-connect-remove-tab", html, StringComparison.Ordinal);
        Assert.Equal(1, await DeletedAsync());
    }

    [Theory]
    [InlineData("docked")]
    [InlineData("only a tab")]
    public async Task A_tab_that_was_there_before_isnt_offered(string before)
    {
        var admin = await SignInAsync();
        if (before == "docked")
        {
            await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
            await _app.WithDbAsync(db => db.Secrets.ExecuteDeleteAsync(Ct));
        }
        else
        {
            await _app.WithDbAsync(async db =>
            {
                db.Tabs.Add(new Tab { Name = "My SHIP", Url = FakeShip.Origin + "/", Type = TabType.Iframe, Image = "/icons/tab.svg" });
                return await db.SaveChangesAsync(Ct);
            });
        }

        var attempt = await KeptAsync(admin);

        Assert.Equal(before == "docked", attempt.WasDocked);
        Assert.Null(attempt.RemovableTab);
        Assert.Contains("which you had already, stays docked", attempt.Ended, StringComparison.Ordinal);
        Assert.NotNull(await Connect.RemoveTabAsync(admin.User, attempt.Id));
        Assert.DoesNotContain("data-hp-connect-remove-tab", await PageAsync(admin, attempt, (_, _) => Task.CompletedTask), StringComparison.Ordinal);
        Assert.True(await DockedAsync());
        Assert.Single(await AuditAsync(), a => a.Action == ShipConnect.OtherIssuerAction);
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("moved", true)]
    [InlineData("grants")]
    [InlineData("docked again")]
    [InlineData("undocked")]
    [InlineData("removed")]
    public async Task A_tab_changed_or_removed_since_isnt_offered(string what, bool offered = false)
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);
        var id = (await ShipTabAsync()).Id;
        Assert.True(await Connect.CanRemoveTabAsync(attempt));

        await (what switch
        {
            "renamed" => _app.WithDbAsync(db => db.Tabs.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "Mine"), Ct)),
            // Its place in the menu changes with every other tab.
            "moved" => _app.WithDbAsync(db => db.Tabs.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Order, 77), Ct)),
            "removed" => _app.WithDbAsync(db => db.Tabs.Where(t => t.Id == id).ExecuteDeleteAsync(Ct)),
            _ => DockEntryAsync(apps =>
            {
                if (what == "undocked")
                {
                    apps.Apps.Remove(id);
                }
                else if (what == "grants")
                {
                    apps.Apps[id].Grants = "theme";
                }
                else
                {
                    apps.Apps[id].Paired = apps.Apps[id].Paired.AddMinutes(1);
                }
            }),
        });

        Assert.Equal(offered, await Connect.CanRemoveTabAsync(attempt));
        Assert.Equal(offered, await Connect.RemoveTabAsync(admin.User, attempt.Id) is null);
        Assert.Equal(offered ? 1 : 0, await DeletedAsync());
        Assert.Equal(offered || what == "removed" ? 0 : 1, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Id == id, Ct)));
    }

    [Fact]
    public async Task Only_the_admin_who_connected_removes_it_here()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);

        Assert.NotNull(await Connect.RemoveTabAsync((await SignInAsync()).User, attempt.Id));
        await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, GroupLevels.CoAdmin), Ct));
        Assert.Equal(403, (await Connect.RemoveTabAsync(admin.User, attempt.Id))?.Status);

        Assert.True(await DockedAsync());
        Assert.Equal(0, await DeletedAsync());
    }

    private async Task<int> DockEntryAsync(Action<DockApps> change)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var apps = await DockApps.LoadAsync(store, Ct);
        change(apps);
        await store.SaveAsync(DockApps.Section, apps, Ct);
        return 0;
    }

    /// <summary>The attempt's page, with the answer it gets when it asks whether to delete; its HTML afterwards.</summary>
    private async Task<string> PageAsync(Admin admin, ShipConnectAttempt attempt, Func<ConnectShipPage, Action<bool>, Task> use)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        ((IHostEnvironmentNavigationManager)scope.ServiceProvider.GetRequiredService<NavigationManager>()).Initialize(Current.AbsoluteUri, new Uri(Current, $"{ShipConnect.PagePath}?attempt={attempt.Id}").AbsoluteUri);
        var yes = false;
        scope.ServiceProvider.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            dialog.Dismiss(yes ? DialogResult.Ok(true) : DialogResult.Cancel());
            return Task.CompletedTask;
        };
        await using var renderer = new AdminPageRefreshTests.PageRenderer(scope.ServiceProvider);
        ConnectShipPage page = null!;
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(CascadingValue<Task<AuthenticationState>>), ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = Task.FromResult(new AuthenticationState(Sessions.CreatePrincipal(admin.User.Id!.Value, admin.User.Username!, GroupLevels.Admin, admin.User.SessionId!))),
                ["ChildContent"] = (RenderFragment)(builder =>
                {
                    builder.OpenComponent<ConnectShipPage>(0);
                    builder.AddComponentReferenceCapture(1, instance => page = (ConnectShipPage)instance);
                    builder.CloseComponent();
                }),
            }));
            await root.QuiescenceTask;
            await use(page, answer => yes = answer);
            await ((IHandleEvent)page).HandleEventAsync(new EventCallbackWorkItem(() => { }), null);
            return root.ToHtmlString();
        });
    }
}
