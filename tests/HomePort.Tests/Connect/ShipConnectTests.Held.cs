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
using Microsoft.AspNetCore.Http;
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

    private static OidcPreset Ship => OidcPresets.Find(OidcPresets.Ship)!;

    private Task<RightsQuestion?> AskAsync(OidcProviderSettings form) =>
        OidcAdminRights.QuestionAsync(_app.Scopes, now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(Ship, now.GetProvider(OidcPresets.Ship), form, now.Global)), Ct);

    private Task<string?> SaveFormAsync(Admin admin, OidcProviderSettings form, RightsQuestion? agreed) =>
        OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, FormSnapshot.Copy(form), "another-secret", Confirmed.Passed, Ct, agreed: agreed);

    private async Task<OidcProviderSettings> FormElsewhereAsync()
    {
        var form = FormSnapshot.Copy(await ProviderAsync());
        (form.DiscoveryUrl, form.ClientId) = (Elsewhere, "other-client");
        return form;
    }

    private async Task MapAsync(string group, int level)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var global = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
        global.GroupMappings = new(global.GroupMappings ?? []) { [group] = level };
        await store.SaveAsync(OidcSettings.Section, global, Ct);
    }

    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.CoAdmin)]
    [InlineData(GroupLevels.PowerUser)]
    public async Task Pointed_at_another_address_the_question_names_them_and_only_its_yes_lets_them_go(int level)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var form = await FormElsewhereAsync();
        form.GroupMappings = new() { ["Crew"] = level };

        var question = await AskAsync(form);
        Assert.Contains("\"Crew\"", question!.Text, StringComparison.Ordinal);
        Assert.Equal([new(OidcPresets.Ship, "Crew", level)], question.LetGo);

        // About another group, or nobody was asked: it stays.
        Assert.Equal(OidcAdminActions.HeldChanged, await SaveFormAsync(admin, form, question with { LetGo = [new(OidcPresets.Ship, "Others", level)] }));
        Assert.Null(await SaveFormAsync(admin, form, null));
        Assert.Equal(("other-client", "Crew"), ((await ProviderAsync()).ClientId, Assert.Single((await ProviderAsync()).HeldGroups!)));

        // What was asked is about the settings as they are now.
        question = await AskAsync(form);
        Assert.Null(await SaveFormAsync(admin, form, question));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
        Assert.Null((await ProviderAsync()).HeldFor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_client_at_the_same_ship_keeps_them_waiting(bool following)
    {
        var admin = await ConnectedWithLeftoversAsync();
        if (following)
        {
            await using var scope = _app.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeShip.Origin }, Ct);
        }

        var form = FormSnapshot.Copy(await ProviderAsync());
        form.ClientId = "other-client";

        var question = await AskAsync(form);
        Assert.Empty(question?.LetGo ?? []);
        Assert.Null(await SaveFormAsync(admin, form, question is null ? null : question with { LetGo = [new(OidcPresets.Ship, "Crew", GroupLevels.Admin)] }));
        Assert.Equal(("other-client", "Crew"), ((await ProviderAsync()).ClientId, Assert.Single((await ProviderAsync()).HeldGroups!)));
        Assert.False((await HeldAsync(admin)).Elsewhere);
    }

    [Fact]
    public async Task The_question_names_them_too_when_ship_isnt_asked_for_its_groups()
    {
        await ConnectedWithLeftoversAsync();
        var form = await FormElsewhereAsync();
        (form.Scopes, form.LinkAdmins, form.TrustUsernames) = (["openid", "profile"], true, true);

        var question = await AskAsync(form);

        Assert.Contains("\"Crew\"", question!.Text, StringComparison.Ordinal);
        Assert.Contains("can sign in as them", question.Text, StringComparison.Ordinal);
        Assert.Equal("Crew", Assert.Single(question.LetGo).Group);
    }

    [Fact]
    public async Task A_shared_mapping_raised_after_the_question_isnt_let_go()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => p.GroupMappings = null);
        await MapAsync("Crew", GroupLevels.CoAdmin);
        var form = await FormElsewhereAsync();
        var question = await AskAsync(form);
        Assert.Equal(GroupLevels.CoAdmin, Assert.Single(question!.LetGo).Level);
        await MapAsync("Crew", GroupLevels.Admin);

        Assert.Equal(OidcAdminActions.HeldChanged, await SaveFormAsync(admin, form, question));

        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
    }

    /// <summary>What another Admin may save while the question is open.</summary>
    private async Task MeanwhileAsync(string what)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var shared = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
        switch (what)
        {
            case "updates":
                shared.UpdateGroupsOnLogin = true;
                break;
            case "new accounts":
                shared.AutoCreateUsers = !shared.AutoCreateUsers;
                break;
            case "default group":
                shared.DefaultGroupId = GroupLevels.PowerUser;
                break;
            case "order":
                shared.GroupMappingMode = shared.GroupMappingMode == OidcSettings.ModeHighest ? OidcSettings.ModeFirst : OidcSettings.ModeHighest;
                break;
            case "level":
                shared.GroupMappings = new(shared.GroupMappings!) { ["Crew"] = GroupLevels.CoAdmin };
                break;
            case "another mapping":
                shared.GroupMappings = new(shared.GroupMappings!) { ["More"] = GroupLevels.PowerUser };
                break;
        }

        await store.SaveAsync(OidcSettings.Section, shared, Ct);
    }

    private async Task UpdatesOffAsync()
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var shared = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
        shared.UpdateGroupsOnLogin = false;
        await store.SaveAsync(OidcSettings.Section, shared, Ct);
    }

    [Theory]
    [InlineData("updates")]
    [InlineData("new accounts")]
    [InlineData("default group")]
    [InlineData("order")]
    [InlineData("level")]
    [InlineData("another mapping")]
    public async Task A_yes_is_only_for_what_its_question_said(string what)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await UpdatesOffAsync();
        var form = await FormElsewhereAsync();
        var asked = (await AskAsync(form))!;
        Assert.Contains("People who already have an account keep their group", asked.Text, StringComparison.Ordinal);

        await MeanwhileAsync(what);

        Assert.Equal(OidcAdminActions.HeldChanged, await SaveFormAsync(admin, form, asked));
        Assert.Equal((FakeShip.Origin, "Crew"), (ShipSignIn.Origin((await ProviderAsync()).DiscoveryUrl), Assert.Single((await ProviderAsync()).HeldGroups!)));
        // Asked again, it goes by what's true now.
        Assert.Null(await SaveFormAsync(admin, form, await AskAsync(form)));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
    }

    [Theory]
    [InlineData("updates")]
    [InlineData("new accounts")]
    [InlineData("default group")]
    [InlineData("order")]
    [InlineData("level")]
    [InlineData("another mapping")]
    public async Task Deciding_after_the_address_changed_is_also_only_for_what_was_said(string what)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await UpdatesOffAsync();
        await ChangeAsync(p => p.DiscoveryUrl = Elsewhere);
        var asked = (await HeldMappings.QuestionAsync(_app.Scopes, OidcPresets.Ship, Ct))!;

        await MeanwhileAsync(what);

        Assert.Equal(OidcAdminActions.HeldChanged, (await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, asked, Confirmed.Passed, Ct))?.Message);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
        var again = (await HeldMappings.QuestionAsync(_app.Scopes, OidcPresets.Ship, Ct))!;
        Assert.Equal(what == "updates", again.Text.Contains("everyone in \"Crew\" becomes an Admin", StringComparison.Ordinal));
        Assert.Null(await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, again, Confirmed.Passed, Ct));
    }

    private Task<RightsQuestion?> AskSharedAsync(OidcSettings form) =>
        OidcAdminRights.QuestionAsync(_app.Scopes, now => OidcAdminRights.WithShared(now, OidcAdminActions.SharedAsSaved(now.Global, form, null)), Ct);

    private Task<string?> SaveSharedAsync(Admin admin, OidcSettings form, RightsQuestion? agreed) =>
        OidcAdminActions.SaveGlobalAsync(_app.Scopes, admin.User, FormSnapshot.Copy(form), null, Confirmed.Passed, Ct, agreed);

    [Theory]
    [InlineData("shared")]
    [InlineData("provider")]
    public async Task A_save_that_asked_nothing_asks_when_a_mapping_was_let_go_meanwhile(string where)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await UpdatesOffAsync();
        var (shared, form) = (FormSnapshot.Copy((await ConfigAsync()).Global), FormSnapshot.Copy(await ProviderAsync()));
        shared.UpdateGroupsOnLogin = true;
        form.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
        Task<RightsQuestion?> AskNowAsync() => where == "shared" ? AskSharedAsync(shared) : AskAsync(form);
        Task<string?> SaveAsync(RightsQuestion? agreed) => where == "shared" ? SaveSharedAsync(admin, shared, agreed) : SaveFormAsync(admin, form, agreed);
        // It waits, so nobody gets anything.
        Assert.Null(await AskNowAsync());
        // While the box to confirm it's them is open, another Admin lets it go.
        _app.Writes.Before = async () =>
        {
            _app.Writes.Before = null;
            await ChangeAsync(p => (p.HeldGroups, p.HeldFor) = ([], null));
        };

        Assert.Equal(OidcAdminActions.HeldChanged, await SaveAsync(null));

        var (config, provider) = (await ConfigAsync(), await ProviderAsync());
        Assert.False(provider.ShouldUpdateGroups(config.Global));
        var asked = (await AskNowAsync())!;
        Assert.Contains("everyone in \"Crew\" becomes an Admin", asked.Text, StringComparison.Ordinal);
        Assert.Null(await SaveAsync(asked));
    }

    [Fact]
    public async Task A_save_that_asked_nothing_while_following_ship_asks_when_that_stopped_meanwhile()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => (p.HeldGroups, p.HeldFor) = ([], null));
        await FollowAsync(true);
        var shared = FormSnapshot.Copy((await ConfigAsync()).Global);
        shared.GroupMappings = new(shared.GroupMappings!) { ["Visitors"] = GroupLevels.Admin };
        Assert.Null(await AskSharedAsync(shared));
        _app.Writes.Before = async () =>
        {
            _app.Writes.Before = null;
            await FollowAsync(false);
        };

        Assert.Equal(OidcAdminActions.HeldChanged, await SaveSharedAsync(admin, shared, null));
        Assert.Contains("\"Visitors\"", (await AskSharedAsync(shared))!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopping_to_follow_ship_asks_about_what_counts_from_then_on()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await FollowAsync(true);
        // Held: nothing to ask.
        Assert.Null(await AfterFollowingAsync());
        await ChangeAsync(p => (p.HeldGroups, p.HeldFor) = ([], null));
        var asked = (await AfterFollowingAsync())!;
        Assert.Contains("\"Crew\"", asked.Text, StringComparison.Ordinal);

        Assert.Equal(OidcAdminActions.HeldChanged, (await StopAsync(null))?.Message);
        await MapAsync("Visitors", GroupLevels.Admin);
        Assert.Equal(OidcAdminActions.HeldChanged, (await StopAsync(asked))?.Message);
        // Only the confirmation is left then, which this session can't give while HomePort follows SHIP.
        Assert.Equal("stepup.needs-2fa", (await StopAsync(await AfterFollowingAsync()))?.Code);

        Task<RightsQuestion?> AfterFollowingAsync() => _app.WithDbAsync(db => OidcAdminRights.AfterFollowingAsync(db, new SettingsStore(db, TimeProvider.System), Ct));

        async Task<AdminError?> StopAsync(RightsQuestion? agreed)
        {
            await using var scope = _app.App.Services.CreateAsyncScope();
            return await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => ShipSwitch.TurnOffAsync(
                scope.ServiceProvider, admin.User, scope.ServiceProvider.GetRequiredService<TimeProvider>(), null, new HashSet<int>(), null, Ct, agreed), Ct);
        }
    }

    private async Task FollowAsync(bool on)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct);
        (settings.On, settings.Issuer) = (on, FakeShip.Origin);
        await store.SaveAsync(ShipDirectorySettings.Section, settings, Ct);
    }

    [Fact]
    public async Task Group_updates_switched_on_later_let_nothing_go()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await UpdatesOffAsync();
        await ChangeAsync(p => p.DiscoveryUrl = Elsewhere);

        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            var shared = FormSnapshot.Copy((await ConfigAsync()).Global);
            shared.UpdateGroupsOnLogin = true;
            Assert.Null(await OidcAdminActions.SaveGlobalAsync(_app.Scopes, admin.User, shared, Confirmed.Passed, Ct));
        }

        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
        // Nor does saving the provider after that, without a yes that names it.
        var form = FormSnapshot.Copy(await ProviderAsync());
        form.Name = "Our SHIP";
        Assert.Null(await SaveFormAsync(admin, form, null));
        Assert.Equal(("Our SHIP", "Crew"), ((await ProviderAsync()).Name, Assert.Single((await ProviderAsync()).HeldGroups!)));
        Assert.Contains("\"Crew\"", (await AskAsync(form))!.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/Crew", true)]
    [InlineData(" crew ", true)]
    [InlineData("EXAMPLE\\Crew", true)]
    [InlineData("crew@example.test", true)]
    [InlineData("staff/Crew", true)]
    [InlineData("Crewmates", false)]
    [InlineData("Crew/Night", false)]
    public async Task Another_spelling_of_a_held_mapping_waits_too(string spelling, bool held)
    {
        foreach (var shared in new[] { true, false })
        {
            var admin = await ConnectedWithLeftoversAsync();
            await RenamedAsync(admin, spelling, shared);

            var provider = await ProviderAsync();
            var table = provider.MappingTable((await ConfigAsync()).Global);
            Assert.False(table.ContainsKey("Crew") && !provider.Holds("Crew"));
            Assert.Equal(held, provider.Holds(spelling.Trim()));
            // By the rule sign-in uses: what Crew's people are sent gives nobody a level.
            Assert.All(SentForCrew,
                sent => Assert.True(GroupMapper.Find(table, sent) is not { } found || provider.Holds(found.Key) || found.Key == "Family"));
            await ResetShipAsync();
        }
    }

    private static readonly string[] SentForCrew = ["Crew", "/Crew", "EXAMPLE\\Crew", "crew@example.test", "staff/Crew"];

    /// <summary>An Admin writes the mapping another way, in the shared mappings or the provider's own.</summary>
    private async Task RenamedAsync(Admin admin, string spelling, bool shared)
    {
        var mappings = new Dictionary<string, int> { [spelling] = GroupLevels.Admin, ["Family"] = GroupLevels.PowerUser };
        if (shared)
        {
            var settings = FormSnapshot.Copy((await ConfigAsync()).Global);
            settings.GroupMappings = mappings;
            Assert.Null(await SaveSharedAsync(admin, settings, await AskSharedAsync(settings)));
            return;
        }

        var form = FormSnapshot.Copy(await ProviderAsync());
        form.GroupMappings = mappings;
        // A yes to the ordinary question isn't one for it.
        Assert.Null(await SaveFormAsync(admin, form, await AskAsync(form)));
    }

    private async Task ResetShipAsync()
    {
        await StartOverAsync();
        await _app.WithDbAsync(db => db.AuditLog.ExecuteDeleteAsync(Ct));
    }

    [Fact]
    public async Task Another_spelling_is_let_go_by_the_yes_that_names_it()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var form = FormSnapshot.Copy(await ProviderAsync());
        form.GroupMappings = new() { ["Crew"] = GroupLevels.Admin, ["/Crew"] = GroupLevels.CoAdmin };
        Assert.Null(await SaveFormAsync(admin, form, await AskAsync(form)));
        Assert.Equal(["Crew", "/Crew"], (await ProviderAsync()).HeldGroups!);
        Assert.Contains(await _app.WithDbAsync(db => db.AuditLog.Where(a => a.Action == OidcAdminActions.AdminGroupsAction).ToListAsync(Ct)), a => a.Detail!.Contains("/Crew", StringComparison.Ordinal));

        form = await FormElsewhereAsync();
        var asked = (await AskAsync(form))!;
        Assert.Equal(["/Crew", "Crew"], asked.LetGo.Select(m => m.Group).Order(StringComparer.Ordinal));
        Assert.Null(await SaveFormAsync(admin, form, asked));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
    }

    [Fact]
    public async Task A_form_from_before_other_changes_isnt_refused_for_what_the_save_puts_right_itself()
    {
        var admin = await ConnectedWithLeftoversAsync();
        var loaded = FormSnapshot.Copy(await ProviderAsync());
        var form = FormSnapshot.Copy(loaded);
        (form.DiscoveryUrl, form.ClientId, form.PinnedKeys) = (Elsewhere, "other-client", [" " + new string('A', 43) + "= "]);
        // User attributes has a page of its own, and its save doesn't touch this form.
        await ChangeAsync(p => p.Attributes = new() { Email = "mail" });

        var asked = await OidcAdminRights.QuestionAsync(_app.Scopes, now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(Ship, now.GetProvider(OidcPresets.Ship), form, now.Global, loaded)), Ct);

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "another-secret", Confirmed.Passed, Ct, loaded: loaded, agreed: asked));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_ship_page_turns_single_sign_on_on_with_the_same_yes(bool changed)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => p.HeldFor = Elsewhere);
        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            var shared = (await ConfigAsync()).Global;
            (shared.Enabled, shared.UpdateGroupsOnLogin) = (false, false);
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(OidcSettings.Section, shared, Ct);
        }

        var loaded = await ProviderAsync();
        var request = new ShipSetupRequest(FakeShip.Origin, loaded.ClientId, "another-secret", true, false, true);
        var asked = (await OidcAdminRights.QuestionAsync(_app.Scopes, now => ShipSignIn.After(now, request, loaded), Ct))!;
        Assert.Equal("Crew", Assert.Single(asked.LetGo).Group);
        if (changed)
        {
            await MeanwhileAsync("updates");
        }

        Assert.Equal(changed ? OidcAdminActions.HeldChanged : null, await ShipSignIn.SaveAsync(_app.Scopes, admin.User, request, Ct, Confirmed.Passed, loaded: loaded, agreed: asked));
        Assert.Equal((!changed, changed ? 1 : 0), ((await ConfigAsync()).Global.Enabled, (await ProviderAsync()).HeldGroups!.Count));
    }

    [Fact]
    public async Task An_address_changed_without_the_page_can_still_be_decided()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => p.DiscoveryUrl = Elsewhere);
        var held = await HeldAsync(admin);
        Assert.True(held.Elsewhere);
        Assert.Contains("another address", held.Unknown, StringComparison.Ordinal);
        var question = (await HeldMappings.QuestionAsync(_app.Scopes, OidcPresets.Ship, Ct))!;
        Assert.Contains("\"Crew\"", question.Text, StringComparison.Ordinal);

        // Changed again after the question.
        await ChangeAsync(p => p.DiscoveryUrl = "https://third.example.test/.well-known/openid-configuration");
        Assert.Equal(OidcAdminActions.HeldChanged, (await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, question, Confirmed.Passed, Ct))?.Message);
        await ChangeAsync(p => p.DiscoveryUrl = Elsewhere);
        Assert.Equal(StatusCodes.Status403Forbidden, (await HeldMappings.LetGoAsync(_app.Scopes, (await SignInAsync(GroupLevels.CoAdmin)).User, OidcPresets.Ship, question, Confirmed.Passed, Ct))?.Status);
        Assert.NotNull((await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, question, new Confirmation(null), Ct))?.Ask);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);

        Assert.Null(await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, question, Confirmed.Passed, Ct));
        Assert.Empty((await ProviderAsync()).HeldGroups!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inside_another_page_it_goes_on_in_a_tab_of_its_own(bool framed)
    {
        var admin = await SignInAsync();
        await using var scope = _app.App.Services.CreateAsyncScope();
        ((Microsoft.AspNetCore.Components.Routing.IHostEnvironmentNavigationManager)scope.ServiceProvider.GetRequiredService<NavigationManager>()).Initialize(Current.AbsoluteUri, Current.AbsoluteUri);
        await using var renderer = new AdminPageRefreshTests.PageRenderer(scope.ServiceProvider);
        ConnectShipPage page = null!;
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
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
            page.SetFramed(framed);
            await ((IHandleEvent)page).HandleEventAsync(new EventCallbackWorkItem(() => { }), null);
            return root.ToHtmlString();
        });

        Assert.Equal(framed, html.Contains("Continue in a new tab", StringComparison.Ordinal));
        Assert.Equal(framed, html.Contains("target=\"_blank\"", StringComparison.Ordinal));
        Assert.Equal(!framed, html.Contains("Continue to SHIP", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_return_from_before_a_restart_goes_to_the_connect_page()
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        back["state"] = new string('a', 43);

        using var response = await ReturnAsync(admin, back);

        var target = response.Headers.Location!.OriginalString;
        Assert.Equal(ShipConnect.PagePath + "?attempt=over", target);
        var page = await admin.Browser.GetStringAsync(new Uri(target, UriKind.Relative), Ct);
        Assert.Contains("Start again", page, StringComparison.Ordinal);
        Assert.DoesNotContain("tab's editor", page, StringComparison.Ordinal);
        Assert.Empty(_ship.Exchanges);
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_group_that_matches_a_waiting_mapping_gives_nothing_through_another_one(bool shared, bool without)
    {
        // Sign-in looks this one up as "Owners" before "Crew".
        const string Sent = "Crew@example.test/Owners";
        var admin = await SignInAsync();
        await _app.ConfigureAsync(OidcPresets.Ship, s =>
        {
            s.UpdateGroupsOnLogin = true;
            s.GroupMappings = new() { ["Crew"] = GroupLevels.Admin };
        }, p => p.HeldGroups = ["Crew"]);
        using var browser = await BrowserAsync(null);
        _app.Idp.Claims["amr"] = new[] { "mfa" };
        async Task<int> LevelAsync(string sent)
        {
            _app.Idp.Claims["groups"] = new[] { sent };
            using (await _app.SignInAsync(browser, OidcPresets.Ship))
            {
            }

            return (await _app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "alice", Ct))).GroupId;
        }

        var before = await LevelAsync(Sent);
        Assert.NotEqual(GroupLevels.Admin, before);
        Dictionary<string, int> mappings = without ? new() { ["Owners"] = GroupLevels.Admin } : new() { ["Crew"] = GroupLevels.Admin, ["Owners"] = GroupLevels.Admin };
        if (shared)
        {
            var settings = FormSnapshot.Copy((await ConfigAsync()).Global);
            settings.GroupMappings = mappings;
            Assert.Null(await SaveSharedAsync(admin, settings, await AskSharedAsync(settings)));
        }
        else
        {
            var form = FormSnapshot.Copy(await ProviderAsync());
            form.GroupMappings = mappings;
            Assert.Null(await OidcAdminActions.SaveProviderAsync(
                _app.Scopes, admin.User, OidcPresets.Ship, form, SecretStore.Masked, Confirmed.Passed, Ct, agreed: await AskAsync(form)));
        }

        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);
        // A mapping that's gone holds nobody back: nothing would say so, and the Admin said yes to "Owners" by name.
        Assert.Equal(without ? GroupLevels.Admin : before, await LevelAsync(Sent));

        // Once the waiting one is let go, and for anybody it has nothing to do with, the new one counts.
        await ChangeAsync(p => p.HeldGroups = []);
        Assert.Equal(GroupLevels.Admin, await LevelAsync(Sent));
        await _app.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, before), Ct));
        await ChangeAsync(p => p.HeldGroups = ["Crew"]);
        Assert.Equal(GroupLevels.Admin, await LevelAsync("staff/Owners"));
    }

    [Fact]
    public async Task A_held_name_nobody_maps_any_more_doesnt_stand_in_the_way_at_another_address()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => p.GroupMappings = new() { ["Family"] = GroupLevels.User });
        var form = await FormElsewhereAsync();
        form.GroupMappings = new() { ["/Crew"] = GroupLevels.Admin, ["Boss"] = GroupLevels.Admin };
        var asked = (await AskAsync(form))!;
        Assert.Contains("\"/Crew\"", asked.Text, StringComparison.Ordinal);

        Assert.Null(await SaveFormAsync(admin, form, asked));

        // As the question said: both count.
        var saved = await ProviderAsync();
        Assert.Equal((0, null), (saved.HeldGroups!.Count, saved.HeldFor));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_save_with_the_yes_it_asked_for_goes_through_and_does_what_was_asked(int seed)
    {
        // Whatever is stored and whatever is on the form: with nobody else around, the write finds the question the page asked.
        string[] names = ["Crew", "/Crew", "crew@y", "x/Crew", "Boss", "Family"];
        string[] addresses = [FakeShip.Origin + "/.well-known/openid-configuration", Elsewhere, "https://third.example.test/.well-known/openid-configuration"];
        int[] levels = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.PowerUser, GroupLevels.User];
        var random = new Random(seed);
        var admin = await SignInAsync();
        bool Coin(int of = 2) => random.Next(of) == 0;
        Dictionary<string, int> Mappings() => names.Where(_ => Coin()).ToDictionary(n => n, _ => levels[random.Next(levels.Length)]);
        string Address() => addresses[random.Next(addresses.Length)];
        for (var i = 0; i < 150; i++)
        {
            await _app.ConfigureAsync(OidcPresets.Ship, s =>
            {
                (s.Enabled, s.UpdateGroupsOnLogin, s.AutoCreateUsers, s.LinkExistingUsers) = (!Coin(5), Coin(), Coin(), Coin());
                s.GroupMappings = Mappings();
            }, p =>
            {
                (p.Enabled, p.DiscoveryUrl, p.LinkAdmins) = (!Coin(5), Address(), Coin(4));
                p.GroupMappings = Coin() ? Mappings() : [];
                p.HeldGroups = [.. names.Where(_ => Coin(3))];
                p.HeldFor = p.HeldGroups.Count == 0 ? null : OidcAdminRights.AddressText(Ship, new() { DiscoveryUrl = Address() });
            });
            var was = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
            string what;
            if (Coin(3))
            {
                var form = FormSnapshot.Copy((await ConfigAsync()).Global);
                (form.Enabled, form.UpdateGroupsOnLogin, form.GroupMappings) = (!Coin(5), Coin(), Mappings());
                what = $"{seed}/{i} shared {Text(was)} -> {System.Text.Json.JsonSerializer.Serialize(form)}";
                var asked = await AskSharedAsync(form);
                Assert.True(await SaveSharedAsync(admin, form, asked) is null, what);
                Assert.True(asked is null or { LetGo.Count: 0 }, what);
                continue;
            }

            var next = FormSnapshot.Copy(was);
            (next.Enabled, next.DiscoveryUrl, next.LinkAdmins) = (!Coin(5), Address(), Coin(4));
            next.GroupMappings = Coin() ? Mappings() : [];
            what = $"{seed}/{i} provider {Text(was)} -> {Text(next)}";
            var question = await AskAsync(next);
            var global = (await ConfigAsync()).Global;
            Assert.True(await SaveFormAsync(admin, next, question) is null, what);
            var saved = await ProviderAsync();
            // Everything that stopped waiting was named, and everything named stopped waiting.
            var freed = saved.MappingTable(global).Keys.Where(k => was.Holds(k) && !saved.Holds(k)).Order(StringComparer.Ordinal).ToList();
            Assert.True(freed.SequenceEqual((question?.LetGo ?? []).Select(m => m.Group).Order(StringComparer.Ordinal)), what);
        }

        static string Text(OidcProviderSettings p) => System.Text.Json.JsonSerializer.Serialize(new { p.Enabled, p.DiscoveryUrl, p.LinkAdmins, p.GroupMappings, p.HeldGroups, p.HeldFor });
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, null)]
    [InlineData(GroupLevels.User, false)]
    public async Task The_list_counts_who_gets_a_level_through_another_mapping_once_this_one_is_let_go(int other, bool? listed)
    {
        _app.Ship.Group("Visitors", [_app.Ship.Person("eve")]);
        var admin = await ConnectedWithLeftoversAsync();
        _app.ClaimValues.Says = group => [group.Name == "Visitors" ? "Crew@example.test/Owners" : group.Name!];
        var table = (await ProviderAsync()).MappingTable((await ConfigAsync()).Global);
        await ChangeAsync(p => p.GroupMappings = new(table) { ["Owners"] = other });

        var held = await HeldAsync(admin);

        Assert.Equal(listed, held.People?.Values.Contains("eve"));
        Assert.Equal(listed is null, held.Unknown?.Contains("“Owners”", StringComparison.Ordinal) ?? false);
    }

    /// <summary>C29 §6: a repair brings back the secret, never a decision, for exactly the saved SHIP and client.</summary>
    [Theory]
    [InlineData("same", true)]
    [InlineData("same, names unknown", true)]
    [InlineData("same, no people", true)]
    [InlineData("rebuilt", true)]
    [InlineData("held", false)]
    [InlineData("another client", false)]
    [InlineData("client in other letters", false)]
    [InlineData("another address", false)]
    [InlineData("worked", false)]
    public async Task A_repair_brings_back_what_counted_and_says_so(string what, bool counts)
    {
        if (what != "same, names unknown")
        {
            SaysNames();
        }

        await BrokenAsync(s => (s.UpdateGroupsOnLogin, s.GroupMappings) = (true, new() { ["Crew"] = GroupLevels.Admin, ["Family"] = GroupLevels.PowerUser }), p =>
        {
            p.HeldGroups = what == "held" ? ["Crew"] : [];
            (p.ClientId, p.DiscoveryUrl, p.Enabled) = (what switch
            {
                "another client" => "older-client",
                "client in other letters" => FakeIdp.ClientId.ToUpperInvariant(),
                _ => FakeIdp.ClientId,
            }, what == "another address" ? string.Empty : p.DiscoveryUrl, what != "another address");
        });
        _ship.Change = answer =>
        {
            var client = (Dictionary<string, object?>)answer["client"]!;
            (client["id"], client["secret"]) = (FakeIdp.ClientId, FakeIdp.ClientSecret);
        };
        var admin = await SignInAsync();
        if (what == "worked")
        {
            // Connected for the people, with a secret that works: nothing stopped counting, so nothing counts "again".
            await using var scope = _app.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), FakeIdp.ClientSecret, Ct);
            _app.Ship.Instead = request => request.RequestUri!.AbsolutePath.Contains("token", StringComparison.Ordinal)
                ? FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest) : null;
        }

        _ship.During = () =>
        {
            if (what == "rebuilt")
            {
                // The same address and client, and other people in the group: only SHIP itself can say that.
                _app.Ship.Items.Clear();
                _app.Ship.Group("Crew", [_app.Ship.Person("eve")]);
            }
            else if (what == "same, no people")
            {
                _app.Ship.Instead = _ => FakeShipFeed.Json(new { error = "insufficient_scope" }, HttpStatusCode.Forbidden);
            }

            return Task.CompletedTask;
        };

        var url = what == "worked"
            ? (await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true, ReplacesSignIn: true), Confirmed.Passed, Ct)).Url!
            : await StartAsync(admin);
        var attempt = await FinishAsync(admin, _ship.Allow(url));

        Assert.True(attempt[ConnectPart.SignIn].State == ConnectState.Done, attempt[ConnectPart.SignIn].Message);
        var held = (await ProviderAsync()).HeldGroups!;
        var mapping = attempt.CountAgain?.SingleOrDefault();
        Assert.Equal((counts, counts || what == "worked"), (mapping is { Group: "Crew", Level: GroupLevels.Admin, Updates: true }, held.Count == 0));
        var audit = await _app.WithDbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == OidcAdminActions.AdminGroupsAction && a.Detail!.Contains("count")).Select(a => a.Detail!).ToListAsync(Ct));
        var html = await admin.Browser.GetStringAsync(new Uri(ShipConnect.PagePath + "?attempt=" + attempt.Id, UriKind.Relative), Ct);
        Assert.Equal(counts, html.Contains("These group mappings count again", StringComparison.Ordinal));
        if (!counts)
        {
            Assert.DoesNotContain(audit, a => a.Contains("again", StringComparison.Ordinal));
            return;
        }

        Assert.Contains(audit, a => a.Contains("\"Crew\"", StringComparison.Ordinal) || a.Contains("again: Crew (level Admin)", StringComparison.Ordinal));
        if (what is "same" or "rebuilt")
        {
            string[] names = what == "same" ? ["anna", "ben"] : ["eve"];
            Assert.Equal(names, mapping!.People!.Values.Order(StringComparer.Ordinal));
            Assert.Contains(audit, a => names.All(name => a.Contains(name, StringComparison.Ordinal)));
            Assert.Contains($"{string.Join(", ", names)}. Whoever is in it becomes Admin", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(mapping!.People);
            Assert.Contains("know who is in this group", html, StringComparison.Ordinal);
        }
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
