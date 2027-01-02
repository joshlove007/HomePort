using System.Net;
using HomePort.Data;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Connect;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Connect;

/// <summary>What waits for an Admin after a connect, and when it may count.</summary>
public sealed partial class ShipConnectTests
{
    private const string Elsewhere = "https://login.example.test/.well-known/openid-configuration";

    /// <summary>A SHIP that says what its groups claim sends, which is the name here.</summary>
    private void SaysNames() => _app.ClaimValues.Says = group => group.Name is { } name ? [name] : [];

    private async Task<Admin> ConnectedWithLeftoversAsync(bool saysNames = true)
    {
        await LeftoversAsync();
        if (saysNames)
        {
            SaysNames();
        }

        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        return admin;
    }

    private async Task<HeldMapping> HeldAsync(Admin admin) => Assert.Single(await HeldMappings.ReadAsync(_app.Scopes, admin.User, OidcPresets.Ship, Ct));

    private async Task<OidcProviderSettings> ProviderAsync() => (await ConfigAsync()).GetProvider(OidcPresets.Ship);

    private async Task ChangeAsync(Action<OidcProviderSettings> change)
    {
        var provider = await ProviderAsync();
        change(provider);
        await using var scope = _app.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(OidcProviderSettings.SectionFor(OidcPresets.Ship), provider, Ct);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CN=Crew,OU=Groups,DC=example,DC=test")]
    public async Task A_mapping_waits_until_ship_says_what_its_claim_sends(string? sends)
    {
        // The feed names the group like the mapping. That alone says nothing.
        var admin = await ConnectedWithLeftoversAsync(saysNames: false);
        _app.ClaimValues.Says = sends is null ? null : _ => [sends];

        var held = await HeldAsync(admin);

        Assert.Null(held.People);
        Assert.Contains(sends is null ? "doesn't say yet" : "doesn't show HomePort a group with this name", held.Unknown, StringComparison.Ordinal);
        Assert.NotNull(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held with { People = new Dictionary<Guid, string>(), Unknown = null }, Confirmed.Passed, Ct));
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
    }

    [Fact]
    public async Task A_group_without_a_name_keeps_it_waiting_until_ship_says_what_it_sends()
    {
        _app.Ship.Group(null, [_app.Ship.Person("eve")]);
        var admin = await ConnectedWithLeftoversAsync();
        _app.ClaimValues.Says = group => group.Name is { } name ? [name] : null;

        Assert.Contains("doesn't say yet", (await HeldAsync(admin)).Unknown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x/Crew", true)]
    [InlineData("/CREW", true)]
    [InlineData("EXAMPLE\\crew", true)]
    [InlineData("crew@example.test", true)]
    [InlineData(" Crew ", true)]
    [InlineData("Crew/x", false)]
    [InlineData("Crews", false)]
    public async Task The_list_has_everyone_sign_in_finds_the_mapping_for(string sends, bool listed)
    {
        _app.Ship.Group("Visitors", [_app.Ship.Person("eve")]);
        var admin = await ConnectedWithLeftoversAsync();
        _app.ClaimValues.Says = group => [group.Name == "Visitors" ? sends : group.Name!];

        var people = (await HeldAsync(admin)).People!.Values;

        Assert.Equal(listed, people.Contains("eve"));
        Assert.Contains("anna", people);
        Assert.Equal(listed, GroupMapper.Find((await ProviderAsync()).MappingTable((await ConfigAsync()).Global), sends) is not null);
    }

    [Fact]
    public async Task A_mapping_changed_right_before_the_save_needs_another_look()
    {
        _app.Ship.Group("Visitors", [_app.Ship.Person("eve")]);
        var admin = await ConnectedWithLeftoversAsync();
        _app.ClaimValues.Says = group => [group.Name == "Visitors" ? "x/Crew" : group.Name!];
        var table = (await ProviderAsync()).MappingTable((await ConfigAsync()).Global);
        // Its own mapping decides for that group, until it's gone.
        await ChangeAsync(p => p.GroupMappings = new(table) { ["x/Crew"] = GroupLevels.User });
        var seen = await HeldAsync(admin);
        Assert.DoesNotContain("eve", seen.People!.Values);
        _app.Writes.Before = async () =>
        {
            _app.Writes.Before = null;
            await ChangeAsync(p => p.GroupMappings = new(table));
        };

        Assert.Equal(HeldMappings.Changed, (await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct))?.Message);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
    }

    [Fact]
    public async Task People_read_from_another_claim_cant_be_allowed()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var seen = await HeldAsync(admin);
        Assert.NotNull(seen.People);
        await ChangeAsync(p => p.GroupClaim = "preferred_username");

        var held = await HeldAsync(admin);

        Assert.Contains("preferred_username", held.Unknown, StringComparison.Ordinal);
        Assert.NotNull(await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct));
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("client")]
    [InlineData("claim")]
    public async Task A_change_right_before_the_save_lets_nothing_go(string what)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var seen = await HeldAsync(admin);
        _app.Writes.Before = async () =>
        {
            _app.Writes.Before = null;
            await ChangeAsync(p =>
            {
                p.DiscoveryUrl = what == "address" ? Elsewhere : p.DiscoveryUrl;
                p.ClientId = what == "client" ? "another" : p.ClientId;
                p.GroupClaim = what == "claim" ? "preferred_username" : p.GroupClaim;
            });
        };

        Assert.Equal(HeldMappings.Changed, (await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct))?.Message);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
    }

    [Fact]
    public async Task Somebody_added_after_the_list_was_shown_needs_another_look()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var seen = await HeldAsync(admin);
        _app.ClaimValues.Says = group => [group.Name == "More" ? "Crew" : group.Name!];
        _app.Ship.Group("More", [_app.Ship.Person("eve")]);

        Assert.Equal(HeldMappings.Changed, (await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct))?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pointed_at_another_provider_the_question_names_them_and_only_its_yes_lets_them_go(bool following)
    {
        var admin = await ConnectedWithLeftoversAsync();
        if (following)
        {
            await using var scope = _app.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeShip.Origin }, Ct);
        }

        var form = FormSnapshot.Copy(await ProviderAsync());
        // HomePort keeps the address while it follows this SHIP.
        (form.DiscoveryUrl, form.ClientId) = (following ? form.DiscoveryUrl : Elsewhere, "other-client");
        var preset = OidcPresets.Find(OidcPresets.Ship)!;
        Assert.Equal(["Crew"], OidcAdminRights.LetGo(preset, await ProviderAsync(), form));
        Assert.Contains("\"Crew\"", await OidcAdminRights.QuestionAsync(_app.Scopes, now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(preset, now.GetProvider(OidcPresets.Ship), form)), Ct), StringComparison.Ordinal);

        // Nobody was asked, or about another group: it stays.
        Assert.Equal(OidcAdminActions.HeldChanged, await SaveAsync([]));
        Assert.Null(await SaveAsync(null));
        Assert.Equal(("other-client", "Crew"), ((await ProviderAsync()).ClientId, Assert.Single((await ProviderAsync()).HeldGroups!)));
        if (!following)
        {
            Assert.Contains("Save the provider", (await HeldAsync(admin)).Unknown, StringComparison.Ordinal);
        }

        Assert.Null(await SaveAsync(["Crew"]));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
        Assert.Null((await ProviderAsync()).HeldFor);

        Task<string?> SaveAsync(IReadOnlyList<string>? agreed) =>
            OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, FormSnapshot.Copy(form), "another-secret", Confirmed.Passed, Ct, agreed: agreed);
    }

    [Fact]
    public async Task At_another_provider_a_mapping_that_makes_no_admin_goes_without_a_question()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var form = FormSnapshot.Copy(await ProviderAsync());
        (form.DiscoveryUrl, form.ClientId, form.GroupMappings) = (Elsewhere, "other-client", new() { ["Crew"] = GroupLevels.PowerUser });

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "another-secret", Confirmed.Passed, Ct));

        Assert.Empty((await ProviderAsync()).HeldGroups!);
    }

    [Fact]
    public async Task The_page_says_what_was_allowed()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var stamp = (await _app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == admin.User.Id, Ct))).SecurityStamp;
        Confirmed.WithPassword(_app.App.Services, admin.User.SessionId!, stamp);
        await using var scope = _app.App.Services.CreateAsyncScope();
        await using var renderer = new AdminPageRefreshTests.PageRenderer(scope.ServiceProvider);
        HeldMappingsPanel panel = null!;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(CascadingValue<Task<AuthenticationState>>), ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = Task.FromResult(new AuthenticationState(Sessions.CreatePrincipal(admin.User.Id!.Value, admin.User.Username!, GroupLevels.Admin, admin.User.SessionId!))),
                ["ChildContent"] = (RenderFragment)(builder =>
                {
                    builder.OpenComponent<HeldMappingsPanel>(0);
                    builder.AddComponentReferenceCapture(1, instance => panel = (HeldMappingsPanel)instance);
                    builder.CloseComponent();
                }),
            }));
            await root.QuiescenceTask;
            await panel.LoadAsync();
            var held = await HeldAsync(admin);

            // Somebody joins after the tick: the click allows nobody, and the tick is gone.
            panel.Tick(held, true);
            _app.Ship.Group("Crew", [_app.Ship.Person("anna"), _app.Ship.Person("eve")]);
            await panel.AllowAsync(held);
            await panel.AllowAsync(await HeldAsync(admin));
            Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);

            held = await HeldAsync(admin);
            panel.Tick(held, true);
            await panel.AllowAsync(held);
            Assert.Empty((await ProviderAsync()).HeldGroups!);
            ((IHandleEvent)panel).HandleEventAsync(new EventCallbackWorkItem(() => { }), null).GetAwaiter().GetResult();
            var html = root.ToHtmlString();
            Assert.Contains("Allowed: Crew gives", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-hp-held-mappings", html, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_box_that_cant_be_unticked_isnt_offered_as_the_way_out()
    {
        Assert.Contains("untick People and groups", ConnectShipPage.KeepsSignIn(follows: false), StringComparison.Ordinal);
        Assert.DoesNotContain("untick", ConnectShipPage.KeepsSignIn(follows: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Who_was_allowed_is_audited_with_names_and_ids_and_the_number()
    {
        for (var i = 0; i < 60; i++)
        {
            _app.Ship.Group($"Team {i}", [_app.Ship.Person($"person-{i:00}")]);
        }

        var admin = await ConnectedWithLeftoversAsync();
        _app.ClaimValues.Says = group => [group.Name!.StartsWith("Team", StringComparison.Ordinal) ? "Crew" : group.Name];
        var held = await HeldAsync(admin);

        Assert.Null(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));

        var detail = (await _app.WithDbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == OidcAdminActions.AdminGroupsAction).OrderByDescending(a => a.Id).FirstAsync(Ct))).Detail!;
        var anna = held.People!.Single(p => p.Value == "anna").Key;
        Assert.Contains($"62 people: anna [{anna}], ben [", detail, StringComparison.Ordinal);
        Assert.Matches(@" and \d+ more\z", detail);
        Assert.InRange(detail.Length, 1000, 1999);
    }

    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.CoAdmin)]
    public async Task An_admin_in_a_waiting_group_stays_what_they_are(int level)
    {
        await _app.ConfigureAsync(OidcPresets.Ship, s =>
        {
            s.UpdateGroupsOnLogin = true;
            s.GroupMappings = new() { ["Crew"] = GroupLevels.CoAdmin, ["Family"] = GroupLevels.PowerUser };
        }, p => p.HeldGroups = ["Crew"]);
        using var browser = await BrowserAsync(null);
        _app.Idp.Claims["groups"] = new[] { "Crew", "Family" };
        _app.Idp.Claims["amr"] = new[] { "mfa" };
        await _app.AddUserAsync("another-admin", GroupLevels.Admin);
        using (await _app.SignInAsync(browser, OidcPresets.Ship))
        {
        }

        await _app.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, level), Ct));
        using (await _app.SignInAsync(browser, OidcPresets.Ship))
        {
        }

        Assert.Equal(level, (await _app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "alice", Ct))).GroupId);
    }

    [Fact]
    public async Task Docking_by_another_admin_meanwhile_counts_as_done()
    {
        var (first, second) = (await SignInAsync(), await SignInAsync());
        var (one, two) = (_ship.Allow(await StartAsync(first)), _ship.Allow(await StartAsync(second)));
        Assert.Equal(ConnectState.Done, (await FinishAsync(first, one))[ConnectPart.Docking].State);

        var docking = (await FinishAsync(second, two))[ConnectPart.Docking];

        Assert.Equal((ConnectState.Done, ConnectNext.None), (docking.State, docking.Next));
        Assert.Contains("Another Admin", docking.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_return_just_in_time_still_docks_when_signing_in_takes_longer()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        _app.Time.Offset += TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(50);
        _ship.During = () =>
        {
            _app.Time.Offset += TimeSpan.FromSeconds(30);
            return Task.CompletedTask;
        };

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.Docking].State));
        Assert.True(await DockedAsync());
    }

    [Fact]
    public async Task A_held_docking_still_ends_after_an_hour()
    {
        var admin = await SignInAsync();
        var attempt = await WaitingAsync(admin);
        _app.Time.Offset += TimeSpan.FromMinutes(61);

        var pairing = _app.App.Services.GetRequiredService<HomePort.Web.Dock.DockPairing>();

        Assert.Equal(HomePort.Web.Dock.DockTurn.Unknown, pairing.Begin(attempt.State, admin.User).Turn);
    }

    [Theory]
    [InlineData("Application/JSON")]
    [InlineData("application/json; charset=UTF-8")]
    public async Task Ships_answer_is_json_however_its_written(string type)
    {
        _ship.ContentType = type;
        var admin = await SignInAsync();

        Assert.Equal(ConnectState.Done, (await FinishAsync(admin, _ship.Allow(await StartAsync(admin))))[ConnectPart.SignIn].State);
        Assert.Equal(_ship.Secrets.Single(), await SecretAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_works_already_is_shown_when_only_docking_was_missing(bool people)
    {
        var admin = await SignInAsync();
        await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        var secret = await SecretAsync();
        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await db.Tabs.ExecuteDeleteAsync(Ct);
        }

        var url = await StartAsync(admin, people: people);
        Assert.DoesNotContain("connect_", url, StringComparison.Ordinal);
        var attempt = await FinishAsync(admin, _ship.Allow(url));

        Assert.Equal((ConnectState.Done, ConnectState.Done, people ? ConnectState.Done : ConnectState.NotAsked),
            (attempt[ConnectPart.Docking].State, attempt[ConnectPart.SignIn].State, attempt[ConnectPart.People].State));
        Assert.Contains("left it as it is", attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Single(_ship.Exchanges);
        Assert.Equal(secret, await SecretAsync());
    }

    [Theory]
    [InlineData("works")]
    [InlineData("refused")]
    [InlineData("declined")]
    [InlineData("docks")]
    [InlineData("unasked")]
    public async Task No_copy_of_the_code_or_the_secret_outlives_its_use(string how)
    {
        var admin = await SignInAsync();
        _ship.Instead = how == "refused" ? _ => FakeShip.Error(HttpStatusCode.BadRequest, "invalid_grant") : null;
        var request = new ConnectRequest(FakeShip.Origin, true, true, CookiesAccepted: true, DockOnly: how == "unasked");
        var back = _ship.Allow((await Connect.StartAsync(admin.User, Current, request, Confirmed.Passed, Ct)).Url!, how == "declined" ? "declined" : "allowed");
        if (how == "unasked")
        {
            back["connect_code"] = new string('a', 43);
        }

        if (how == "docks")
        {
            // Sign-in works, and docking doesn't.
            _ship.App.FrameAncestors.Clear();
        }

        var attempt = await FinishAsync(admin, back);

        Assert.Empty(attempt.Return!.Code);
        Assert.Equal((null, null, null), (attempt.Code, attempt.Verifier, attempt.Registration));
    }

    [Fact]
    public async Task A_secret_that_wasnt_saved_goes_after_an_hour()
    {
        var attempt = await WaitingAsync(await SignInAsync());
        Assert.Empty(attempt.Return!.Code);
        _app.Time.Offset += TimeSpan.FromMinutes(61);

        Assert.True(_app.App.Services.GetRequiredService<ShipConnectAttempts>().Expire(attempt));

        Assert.Equal((null, null, null), (attempt.Code, attempt.Verifier, attempt.Registration));
    }
}
