using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Turning "Users and groups from SHIP" on, what it does to the accounts, its limits, and turning it off again.</summary>
public sealed class ShipFollowerTests : IDisposable
{
    private const string Password = "Correct-horse-1";

    private readonly OidcTestApp _test = new();
    private readonly Guid _bossId;
    private readonly List<Guid> _admins = [];
    private readonly List<Guid> _family = [];
    private Guid _adminGroup;
    private Guid _familyGroup;

    public ShipFollowerTests()
    {
        _bossId = Ship.Person("boss", email: "boss@example.com");
        _admins.Add(_bossId);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeShipFeed Ship => _test.Ship;

    public void Dispose() => _test.Dispose();

    public static TheoryData<string> Cases => ShipRuleCases.Names;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_rules_hold_for_real_accounts(string name)
    {
        using var rules = ShipRuleCases.Get(name);
        await _test.ConfigureAsync(OidcPresets.Ship);
        var ids = new Dictionary<int, int>();
        foreach (var account in rules.Accounts)
        {
            var user = await _test.AddUserAsync(account.Username, account.GroupId, change: u => (u.IdentifiersTrusted, u.DirectoryObjectId, u.Disabled) = (account.NameTrusted, account.DirectoryId, account.Disabled));
            ids[account.Id] = user.Id;
            await _test.WithDbAsync(async db =>
            {
                // An account has one link for each provider. A second old id is who HomePort followed them as.
                db.ExternalLogins.AddRange(account.ShipIds.Select((id, i) => Link($"other{user.Id}-{i}", FakeIdp.Issuer, id, user.Id)));
                db.ExternalLogins.AddRange(account.OldShipIds.Take(1).Select(id => Link(OidcPresets.Ship, "https://old.example.com", id, user.Id)));
                db.ShipAccounts.AddRange(account.OldShipIds.Skip(1).Select(id => ShipFollower.Remember(new ShipAccount { UserId = user.Id, ShipId = id }, user)));
                if (account.BlockedByShip)
                {
                    db.ShipAccounts.Add(ShipFollower.Remember(new ShipAccount { UserId = user.Id, BlockedReason = ShipReasons.Unmatched }, user));
                }

                return await db.SaveChangesAsync(Ct);
            });
        }

        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, _test.Time);
            await store.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer, Links = [.. rules.Links] }, Ct);
            await store.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState { Issuer = FakeIdp.Issuer }, Ct);
            await ShipCopy.WriteAsync(db, await ShipCopy.CompareAsync(db, rules.Ship.Snapshot(), Now, Ct), Ct);
            return await db.SaveChangesAsync(Ct);
        });

        // First without a tick. Then twice: the second time must change nothing.
        for (var i = 0; i < 3; i++)
        {
            int[] users = [.. ids.Where(id => i > 0 || rules.Expected.GetValueOrDefault(id.Key)?.Tick != true).Select(id => id.Value)];
            var ticks = await ShownAsync(users);
            await _test.WithDbAsync(async db =>
            {
                await AdminWrite.RunAsync(db, async () =>
                {
                    await ShipFollower.ApplyAsync(db, new SettingsStore(db, _test.Time), Now, new ShipApproval([], ticks) { AllLosses = true }, Ct);
                    return null;
                }, Ct);
                return true;
            });

            foreach (var (number, expected) in rules.Expected)
            {
                var user = await UserAsync(ids[number]);
                Assert.Equal(expected.Tick && i == 0 ? null : expected.Level, user.Disabled ? null : user.GroupId);
            }
        }
    }

    [Fact]
    public async Task Turning_it_on_does_what_the_preview_said_after_a_backup()
    {
        var alex = Family("alexandra", "alex@example.com");
        var kim = Family("kim");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var alexUser = await AccountAsync("alex", GroupLevels.PowerUser, alex);
        var stranger = await _test.AddUserAsync("stranger", GroupLevels.User);
        await _test.SignedInClientAsync(stranger);

        Assert.Null(await TurnOnAsync(boss));

        var after = await UserAsync(alexUser.Id);
        Assert.Equal(("alexandra", "alex@example.com", GroupLevels.User, false), (after.Username, after.Email, after.GroupId, after.Disabled));
        Assert.True((await UserAsync(stranger.Id)).Disabled);
        Assert.Equal(0, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == stranger.Id && !s.Revoked, Ct)));
        Assert.Equal((GroupLevels.Admin, false), ((await UserAsync(boss.Id)).GroupId, (await UserAsync(boss.Id)).Disabled));
        var added = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "kim", Ct));
        Assert.Equal((GroupLevels.User, ShipFollower.AuthSource, kim, true), (added.GroupId, added.AuthSource, added.DirectoryObjectId, added.IdentifiersTrusted));
        var on = await _test.WithDbAsync(db => db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == ShipSwitch.OnAction, Ct));
        Assert.Contains("Backup ", on.Detail, StringComparison.Ordinal);

        // Turning it on isn't counted against the limit of the next hour.
        Assert.Equal(0, await _test.WithDbAsync(db => db.ShipAccounts.CountAsync(a => a.LastLossAt != null, Ct)));
    }

    [Fact]
    public async Task A_preview_that_is_out_of_date_turns_nothing_on()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        await ReadyAsync(boss);
        var seen = ShipSwitch.Fingerprint(await PlanAsync());
        Ship.Items.Single(i => (string)i["id"]! == alex.ToString())["enabled"] = false;

        var error = await TurnOnAsync(boss, seen);

        Assert.Equal(ShipSwitch.LooksDifferent, error?.Message);
        Assert.False(await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
        Assert.False((await UserAsync(user.Id)).Disabled);
        Assert.Equal(0, await _test.WithDbAsync(db => db.ShipAccounts.CountAsync(Ct)));
    }

    [Fact]
    public async Task Only_an_admin_who_stays_one_and_with_a_local_account_can_turn_it_on()
    {
        Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var other = await _test.AddUserAsync("other", GroupLevels.Admin);
        var co = await _test.AddUserAsync("co", GroupLevels.CoAdmin);
        await ReadyAsync(boss, localAccount: false);

        Assert.Contains("Local account", (await TurnOnAsync(boss, ready: true))!.Message, StringComparison.Ordinal);
        await AddLocalAccountAsync();
        Assert.Contains("You stay an Admin", (await TurnOnAsync(other, ready: true))!.Message, StringComparison.Ordinal);
        Assert.NotNull(await TurnOnAsync(co, ready: true));
        Assert.False(await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
        Assert.Null(await TurnOnAsync(boss, ready: true));
    }

    [Fact]
    public async Task An_admin_matched_by_name_only_must_be_ticked()
    {
        var boss = await _test.AddUserAsync("boss", GroupLevels.Admin);
        await ReadyAsync(boss);

        Assert.Contains("Tick", (await TurnOnAsync(boss, ready: true, ticks: []))!.Message, StringComparison.Ordinal);
        Assert.Null(await TurnOnAsync(boss, ready: true, ticks: [boss.Id]));
    }

    [Fact]
    public async Task The_checklist_names_who_has_to_be_sorted_out_and_which_admins_go()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await AccountAsync("alex", GroupLevels.User, alex);
        // Somebody else's link to the same person, and an Admin nobody in SHIP matches.
        var old = await _test.AddUserAsync("alex.old", GroupLevels.User);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = OidcPresets.Ship, Issuer = FakeIdp.Issuer, Subject = alex.ToString(), UserId = old.Id, Linked = Now });
            return await db.SaveChangesAsync(Ct);
        });
        await _test.AddUserAsync("other", GroupLevels.Admin);
        await ReadyAsync(boss);

        var steps = ShipSwitch.Steps(new ShipReadiness(null, null, Ship.Snapshot(), true, true, await PlanAsync(), new HashSet<int>(), boss.Id, false));

        var sort = steps.Single(s => s.Kind == ShipStepKind.Sort);
        Assert.NotNull(sort.Todo);
        Assert.Contains(sort.Who, w => w.StartsWith("alex: ", StringComparison.Ordinal));
        Assert.Contains(sort.Who, w => w.StartsWith("alex.old: ", StringComparison.Ordinal));
        var admins = steps.Single(s => s.Kind == ShipStepKind.Admins);
        Assert.Null(admins.Todo);
        Assert.StartsWith("other: loses access", Assert.Single(admins.Who), StringComparison.Ordinal);
        Assert.Contains("sorting out", (await TurnOnAsync(boss, ready: true))!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Turning_it_on_applies_everybody_before_the_first_sign_in()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var outside = Ship.Person("outside");
        await AccountAsync("outside", GroupLevels.Admin, outside);
        var lower = Family("lower");
        var second = await AccountAsync("lower", GroupLevels.CoAdmin, lower);

        Assert.Null(await TurnOnAsync(boss));
        // SHIP can't be asked, so only what turning it on did counts.
        Ship.Instead = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        _test.Time.Offset += TimeSpan.FromMinutes(1);

        Assert.Null(await SignInAsync(outside, "outside"));
        Assert.Equal((second.Id, GroupLevels.User), await SignInAsync(lower, "lower"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Turning_it_on_that_stops_halfway_changes_nothing(int after)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        for (var i = 0; i < 4; i++)
        {
            await AccountAsync($"person{i}", GroupLevels.CoAdmin, Family($"person{i}"));
        }

        await ReadyAsync(boss);
        var before = await UsersAsync();
        var changed = 0;
        _test.Saves.Before = data => data.Context!.ChangeTracker.Entries<User>().Any(e => e.Property(u => u.GroupId).IsModified) && ++changed > after
            ? throw new InvalidOperationException("The disk is full.") : Task.CompletedTask;

        var error = await TurnOnAsync(boss, ready: true);
        _test.Saves.Before = null;

        Assert.Contains("nothing changed", error!.Message, StringComparison.Ordinal);
        Assert.True(changed > after);
        Assert.Equal(before, await UsersAsync());
        Assert.False(await _test.WithDbAsync(async db => await db.ShipPeople.AnyAsync(Ct) || await db.ShipAccounts.AnyAsync(Ct) ||
            (await new SettingsStore(db, _test.Time).GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct)).On));
    }

    [Fact]
    public async Task Signing_in_applies_what_a_read_stored_but_couldnt_apply()
    {
        var (_, users) = await FamilyOfAsync(6);
        var (gone, account) = users[0];
        Members(_familyGroup, users.Skip(1).Select(u => u.Id));
        // The copy is stored, then changing the account fails.
        _test.Saves.Before = data => data.Context!.ChangeTracker.Entries<User>().Any(e => e.State == EntityState.Modified)
            ? throw new InvalidOperationException("The disk is full.") : Task.CompletedTask;
        Assert.False(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
        Assert.Null(await SignInAsync(gone, "person1"));
        Assert.False(await _test.WithDbAsync(db => db.Users.Where(u => u.Id == account.Id).Select(u => u.Disabled).SingleAsync(Ct)));
        _test.Saves.Before = null;

        Assert.Null(await SignInAsync(gone, "person1"));

        Assert.True(await _test.WithDbAsync(db => db.Users.Where(u => u.Id == account.Id).Select(u => u.Disabled).SingleAsync(Ct)));
        Assert.Equal((users[1].User.Id, GroupLevels.User), await SignInAsync(users[1].Id, "person2"));
    }

    [Fact]
    public async Task Whoever_waits_for_an_admin_keeps_signing_in_unless_ship_disabled_them()
    {
        var (_, users) = await FamilyOfAsync(6);
        Item(users[0].Id)["enabled"] = false;
        Members(_familyGroup, []);

        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));

        var held = await _test.WithDbAsync(async db => (await new SettingsStore(db, _test.Time).GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, Ct)).Held);
        Assert.Equal(users.Select(u => new ShipHeldLoss(u.User.Id, null)).OrderBy(h => h.UserId), held);
        Assert.Null(await SignInAsync(users[0].Id, "person1"));
        Assert.Equal((users[1].User.Id, GroupLevels.User), await SignInAsync(users[1].Id, "person2"));
    }

    [Fact]
    public async Task One_or_two_losses_happen_by_themselves_and_access_comes_back()
    {
        var alex = Family("alex");
        var robin = Family("robin");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var alexUser = await AccountAsync("alex", GroupLevels.User, alex);
        var robinUser = await AccountAsync("robin", GroupLevels.User, robin);
        Assert.Null(await TurnOnAsync(boss));
        await _test.SignedInClientAsync(alexUser);

        Item(alex)["enabled"] = false;
        _family.Remove(robin);
        Members(_familyGroup, _family);
        await ReadAsync();

        Assert.True((await UserAsync(alexUser.Id)).Disabled);
        Assert.Equal(0, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == alexUser.Id && !s.Revoked, Ct)));
        Assert.True((await UserAsync(robinUser.Id)).Disabled);
        Assert.Equal([ShipReasons.Disabled, ShipReasons.NoGroup], await ReasonsAsync(alexUser.Id, robinUser.Id));

        Item(alex)["enabled"] = true;
        await ReadAsync();
        Assert.False((await UserAsync(alexUser.Id)).Disabled);
        Assert.True((await UserAsync(robinUser.Id)).Disabled);
    }

    [Fact]
    public async Task Somebody_an_admin_disabled_here_stays_disabled()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        Assert.Null(await TurnOnAsync(boss));
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true), Ct));

        await ReadAsync();
        Item(alex)["enabled"] = false;
        await ReadAsync();
        Item(alex)["enabled"] = true;
        await ReadAsync();

        Assert.True((await UserAsync(user.Id)).Disabled);
    }

    [Fact]
    public async Task Too_many_losses_all_wait_and_only_the_approved_ones_happen()
    {
        var (boss, users) = await FamilyOfAsync(4);
        var kim = Family("kim");
        Members(_familyGroup, [kim]);
        await ReadAsync();

        Assert.All(await Task.WhenAll(users.Select(u => UserAsync(u.User.Id))), u => Assert.False(u.Disabled));
        // New people still get in.
        Assert.True(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.DirectoryObjectId == kim, Ct)));
        Assert.Single(await AuditAsync(ShipFollower.HeldAction));
        await ReadAsync();
        Assert.Single(await AuditAsync(ShipFollower.HeldAction));

        // Approving one doesn't let the other three through, now or at the next look.
        var first = users[0].User;
        Assert.Null(await ApproveAsync(boss, [new ShipHeldLoss(first.Id, null)]));
        await ReadAsync();
        Assert.Equal([true, false, false, false], (await Task.WhenAll(users.Select(u => UserAsync(u.User.Id)))).Select(u => u.Disabled));

        // Put right in SHIP, they leave the list.
        Members(_familyGroup, _family.Skip(1));
        await ReadAsync();
        Assert.Empty((await StateAsync()).Held);
        Assert.Equal(ShipSwitch.LooksDifferent, (await ApproveAsync(boss, [new ShipHeldLoss(users[1].User.Id, null)]))?.Message);
    }

    [Fact]
    public async Task Losses_one_after_another_count_together_for_an_hour()
    {
        var (_, users) = await FamilyOfAsync(4);
        for (var gone = 1; gone <= 3; gone++)
        {
            Members(_familyGroup, users.Skip(gone).Select(u => u.Id));
            await ReadAsync();
        }

        Assert.Equal([true, true, false, false], (await Task.WhenAll(users.Select(u => UserAsync(u.User.Id)))).Select(u => u.Disabled));
        // It keeps waiting, also when the hour is over.
        _test.Time.Offset += TimeSpan.FromHours(2);
        await ReadAsync();
        Assert.False((await UserAsync(users[2].User.Id)).Disabled);
    }

    [Fact]
    public async Task Somebody_ship_disabled_is_shut_out_at_once_while_the_change_waits()
    {
        var alex = Ship.Person("alex", email: "alex@example.com");
        _admins.Add(alex);
        var alexUser = await AccountAsync("alex", GroupLevels.Admin, alex);
        var (_, users) = await FamilyOfAsync(6);
        using var admin = await _test.SignedInClientAsync(alexUser);
        using var member = await _test.SignedInClientAsync(users[0].User);
        using var other = await _test.SignedInClientAsync(users[1].User);
        Assert.Equal((200, 200, 200), (await GateAsync(admin, 0), await GateAsync(member, 4), await GateAsync(other, 4)));
        // The first read is always a full one, and those only tell who is there.
        await ReadAsync();

        Item(alex)["enabled"] = false;
        Item(users[0].Id)["enabled"] = false;
        foreach (var (id, reason) in new[] { (users[2].Id, "deleted"), (users[3].Id, "out-of-scope") })
        {
            Ship.Reasons[id] = reason;
            Ship.Items.Remove(Item(id));
        }

        Members(_familyGroup, [users[0].Id, users[5].Id]);
        await ReadAsync();

        int[] waiting = [alexUser.Id, users[0].User.Id, users[1].User.Id, users[2].User.Id, users[3].User.Id, users[4].User.Id];
        Assert.Equal(waiting.Order(), (await StateAsync()).Held.Select(h => h.UserId));
        Assert.NotEqual(200, await GateAsync(admin, 0));
        Assert.NotEqual(200, await GateAsync(member, 4));
        Assert.Equal(200, await GateAsync(other, 4));
        // What an API token's owner is asked for as well.
        Assert.True((await UserAsync(alexUser.Id)).Disabled);
        Assert.True((await UserAsync(users[2].User.Id)).Disabled);
        // Only not shared any more: that can be a slip in SHIP, so they keep what they have as well.
        Assert.False((await UserAsync(users[3].User.Id)).Disabled);
        await ReadAsync();
        Assert.Equal(waiting.Order(), (await StateAsync()).Held.Select(h => h.UserId));
        Assert.Single(await AuditAsync(ShipFollower.HeldAction));

        // Enabled again, but in no group: there's nothing to give back.
        Item(users[0].Id)["enabled"] = true;
        Members(_familyGroup, [users[5].Id]);
        await ReadAsync();
        Assert.True((await UserAsync(users[0].User.Id)).Disabled);
    }

    [Fact]
    public async Task Somebody_deleted_in_ship_while_homeport_was_down_is_out_with_the_first_read()
    {
        var (_, users) = await FamilyOfAsync(6);
        using var member = await _test.SignedInClientAsync(users[0].User);
        Assert.Equal(200, await GateAsync(member, 4));
        Ship.Items.Remove(Item(users[0].Id));
        Members(_familyGroup, users.Skip(1).Select(u => u.Id));

        // The first one after a start is always a full one. It doesn't say why, but they're in no group any more.
        await ReadAsync();
        Assert.NotEqual(200, await GateAsync(member, 4));

        // The next minute's read is a full one again, and settles it.
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        await ReadAsync();
        Assert.Equal(ShipReasons.Missing, (await _test.WithDbAsync(db => db.ShipPeople.AsNoTracking().SingleAsync(p => p.Id == users[0].Id, Ct))).RemovedReason);
    }

    [Fact]
    public async Task Getting_admin_access_back_is_written_down_with_the_level()
    {
        var alex = Ship.Person("alex", email: "alex@example.com");
        _admins.Add(alex);
        var user = await AccountAsync("alex", GroupLevels.Admin, alex);
        await FamilyOfAsync(6);
        foreach (var enabled in new[] { false, true })
        {
            Item(alex)["enabled"] = enabled;
            await ReadAsync();
            Assert.Equal(!enabled, (await UserAsync(user.Id)).Disabled);
        }

        // The exact words the security alerts look for.
        Assert.Contains(await AuditAsync("user.update"), a => a.Detail == $"User {user.Id} 'alex': enabled, from SHIP; in group 0");
    }

    [Theory]
    [InlineData("disabled in SHIP", GroupLevels.Admin)]
    [InlineData("disabled in SHIP", GroupLevels.CoAdmin)]
    [InlineData("came from SHIP, put back as before", GroupLevels.Admin)]
    [InlineData("disabled before SHIP, put back as before", GroupLevels.Admin)]
    public async Task An_admin_it_disabled_confirms_again_once_they_are_let_back_in(string way, int level)
    {
        var (fromShip, before) = (way.StartsWith("came", StringComparison.Ordinal), way.StartsWith("disabled before", StringComparison.Ordinal));
        var alex = Ship.Person("alex", email: "alex@example.com");
        // The groups here only make Admins and users, so the Co-Admin gets that level by hand below.
        (level == GroupLevels.Admin ? _admins : _family).Add(alex);
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var id = fromShip ? 0 : (await _test.AddUserAsync("alex", level, change: u => (u.DirectoryObjectId, u.Disabled) = (alex, before))).Id;
        Assert.Null(await TurnOnAsync(boss));
        id = fromShip ? await _test.WithDbAsync(db => db.Users.Where(u => u.DirectoryObjectId == alex).Select(u => u.Id).SingleAsync(Ct)) : id;
        if (before)
        {
            await DisableByHandAsync(boss, id, false);
        }

        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, level), Ct));
        var person = await UserAsync(id);
        Assert.False(person.Disabled);
        var caller = await CallerAsync(person);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await SignInProof.RecordAsync(scope.ServiceProvider, caller.SessionId!, person, "code", null, Ct);
        }

        // Once with what was just given, then by the hours.
        Assert.True(await ConfirmedAsync());
        Assert.True(await ConfirmedAsync());

        if (way == "disabled in SHIP")
        {
            Item(alex)["enabled"] = false;
            await ReadAsync();
            Assert.True((await UserAsync(id)).Disabled);
            Item(alex)["enabled"] = true;
            await ReadAsync();
        }
        else
        {
            Assert.Null(await TurnOffAsync(boss, await UndoRowsAsync()));
            Assert.True((await UserAsync(id)).Disabled);
            await DisableByHandAsync(boss, id, false);
        }

        // Also if the session had been kept, and at the level from before.
        await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Ct));
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, level), Ct));
        Assert.False((await UserAsync(id)).Disabled);
        Assert.False(await ConfirmedAsync());

        async Task<bool> ConfirmedAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return await SignInProof.RequireAsync(AdminCall.ForPage(scope.ServiceProvider, caller), ConfirmGroup.Apps, null, "test-code", Ct) is null;
        }
    }

    [Fact]
    public async Task What_waits_never_holds_up_what_comes_later()
    {
        var (_, users) = await FamilyOfAsync(6);
        Members(_familyGroup, users.Skip(3).Select(u => u.Id));
        await ReadAsync();
        Assert.Equal(3, (await StateAsync()).Held.Count);

        _test.Time.Offset += TimeSpan.FromHours(3);
        Members(_familyGroup, users.Skip(4).Select(u => u.Id));
        await ReadAsync();

        Assert.True((await UserAsync(users[3].User.Id)).Disabled);
        Assert.Equal(users.Take(3).Select(u => u.User.Id), (await StateAsync()).Held.Select(h => h.UserId));
    }

    [Fact]
    public async Task The_last_admin_waiting_holds_only_that_admin()
    {
        var (boss, users) = await FamilyOfAsync(4);
        Members(_adminGroup, []);
        Members(_familyGroup, [.. _family, _bossId]);
        await ReadAsync();
        _test.Time.Offset += TimeSpan.FromDays(1);
        Members(_familyGroup, [.. _family.Skip(1), _bossId]);
        await ReadAsync();

        Assert.True((await UserAsync(users[0].User.Id)).Disabled);
        Assert.Equal([boss.Id], (await StateAsync()).Held.Select(h => h.UserId));
    }

    [Fact]
    public async Task Losing_people_slowly_waits_too()
    {
        var (_, users) = await FamilyOfAsync(12);
        for (var gone = 2; gone <= 12; gone += 2)
        {
            Members(_familyGroup, users.Skip(gone).Select(u => u.Id));
            await ReadAsync();
            _test.Time.Offset += TimeSpan.FromMinutes(61);
        }

        Assert.Equal(4, (await Task.WhenAll(users.Select(u => UserAsync(u.User.Id)))).Count(u => u.Disabled));
        Assert.NotEmpty(await AuditAsync(ShipFollower.HeldAction));
    }

    [Fact]
    public async Task An_admins_own_block_stays_however_often_it_is_turned_off_and_on()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        Assert.Null(await TurnOnAsync(boss));
        Item(alex)["enabled"] = false;
        await ReadAsync();
        Assert.Null(await TurnOffAsync(boss, null));

        await DisableByHandAsync(boss, user.Id, false);
        await DisableByHandAsync(boss, user.Id, true);
        Item(alex)["enabled"] = true;
        Assert.Null(await TurnOnAsync(boss, ready: true));
        await ReadAsync();
        Assert.True((await UserAsync(user.Id)).Disabled);

        // And on by hand first, then blocked by hand while it's on.
        Assert.Null(await TurnOffAsync(boss, null));
        await DisableByHandAsync(boss, user.Id, false);
        Assert.Null(await TurnOnAsync(boss, ready: true));
        await DisableByHandAsync(boss, user.Id, true);
        await ReadAsync();
        Assert.True((await UserAsync(user.Id)).Disabled);
    }

    [Fact]
    public async Task Turning_it_on_again_only_brings_back_who_an_admin_ticks()
    {
        var robin = Family("robin");
        var kim = Family("kim");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var robinUser = await AccountAsync("robin", GroupLevels.User, robin);
        Assert.Null(await TurnOnAsync(boss));
        Assert.Null(await TurnOffAsync(boss, await UndoRowsAsync()));
        var kimId = await _test.WithDbAsync(db => db.Users.Where(u => u.DirectoryObjectId == kim).Select(u => u.Id).SingleAsync(Ct));
        await DisableByHandAsync(boss, robinUser.Id, true);
        Assert.True((await UserAsync(kimId)).Disabled);

        // The checklist names both, and neither stops it from being turned on.
        var plan = await PlanAsync();
        Assert.Equal([robinUser.Id, kimId], plan.Rows.Where(r => r.NeedsTick).Select(r => r.AccountId!.Value).Order());
        // Only who nobody but "Put back as before" blocked is named as that.
        Assert.Equal([kimId], plan.Rows.Where(r => r.OnlyPutBack).Select(r => r.AccountId!.Value));
        var steps = await _test.WithDbAsync(async db => ShipSwitch.Steps(new ShipReadiness(null, null, Ship.Snapshot(), true, true, plan, new HashSet<int> { kimId }, boss.Id, false)));
        var step = steps.Single(s => s.Kind == ShipStepKind.Blocked);
        Assert.Null(step.Todo);
        Assert.Equal(2, step.Who.Count);

        Assert.Null(await TurnOnAsync(boss, ready: true, ticks: [kimId]));
        await ReadAsync();
        Assert.Equal((false, true), ((await UserAsync(kimId)).Disabled, (await UserAsync(robinUser.Id)).Disabled));

        // Blocked by hand while it's on isn't "Put back as before" either.
        await DisableByHandAsync(boss, kimId, true);
        Assert.Null(await TurnOffAsync(boss, await UndoRowsAsync()));
        Assert.DoesNotContain((await PlanAsync()).Rows, r => r.OnlyPutBack);
        Assert.Null(await TurnOnAsync(boss, ready: true, ticks: [kimId]));
        await ReadAsync();

        // Put back, both are as they were before this time.
        Assert.Null(await TurnOffAsync(boss, await UndoRowsAsync()));
        Assert.Equal((true, true), ((await UserAsync(kimId)).Disabled, (await UserAsync(robinUser.Id)).Disabled));
    }

    [Theory]
    [InlineData("disabled", true)]
    [InlineData("disabled", false)]
    [InlineData("deleted", true)]
    [InlineData("deleted", false)]
    public async Task Whoever_ship_shuts_out_cant_be_enabled_here_whichever_came_first(string what, bool hereFirst)
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        Assert.Null(await TurnOnAsync(boss));
        using var client = await _test.SignedInClientAsync(user);
        if (hereFirst)
        {
            await OnlyDisableAsync(user.Id);
        }

        await ReadAsync();
        Assert.Equal(1, await OpenSessionsAsync(user.Id));

        if (what == "disabled")
        {
            Item(alex)["enabled"] = false;
        }
        else
        {
            Ship.Items.Remove(Item(alex));
            Members(_familyGroup, _family.Where(f => f != alex));
        }

        await ReadAsync();
        Ship.Instead = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);

        // Only the saved copy is left to ask now, and both ways on the page ask it.
        Assert.Equal(hereFirst ? [null] : [what], await ReasonsAsync(user.Id));
        Assert.Equal(0, await OpenSessionsAsync(user.Id));
        Assert.Equal(ShipMode.Code, (await LetInAsync(boss, user.Id))?.Code);
        Assert.Equal(ShipMode.Code, (await SaveDisabledAsync(boss, user.Id, false))?.Code);
        Assert.Equal(what, (await _test.WithDbAsync(db => ShipFollower.EnablesAsync(db, _test.Time, Ct)))[user.Id].Reason);
        Assert.True((await UserAsync(user.Id)).Disabled);

        // Nothing is left to do for them, so it isn't tried again every minute.
        Assert.Empty((await _test.WithDbAsync(db => ShipFollower.LookAsync(db, new SettingsStore(db, _test.Time), Now, ShipApproval.None, Ct))).Work);
    }

    [Fact]
    public async Task An_admins_own_block_is_theirs_to_end_once_ship_lets_them_in()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        // Also with the id of somebody from another directory.
        var stranger = await _test.AddUserAsync("stranger", GroupLevels.User, change: u => (u.Disabled, u.DirectoryObjectId) = (true, Guid.NewGuid()));
        Assert.Null(await TurnOnAsync(boss));
        await DisableByHandAsync(boss, user.Id, true);
        Item(alex)["enabled"] = false;
        await ReadAsync();
        Assert.Equal(ShipMode.Code, (await LetInAsync(boss, user.Id))?.Code);

        Item(alex)["enabled"] = true;
        await ReadAsync();
        Assert.True((await UserAsync(user.Id)).Disabled);
        Assert.Null(await LetInAsync(boss, user.Id));
        Assert.False((await UserAsync(user.Id)).Disabled);

        // Somebody SHIP never knew would only be disabled again by the next read.
        Assert.Equal(ShipMode.Code, (await LetInAsync(boss, stranger.Id))?.Code);
        Assert.True((await UserAsync(stranger.Id)).Disabled);
    }

    // What SHIP says about them, and the level that is when it's a clear answer.
    private static readonly (string State, int? Level)[] _enableStates =
    [
        ("Admin", GroupLevels.Admin), ("Co-Admin", GroupLevels.CoAdmin), ("User", GroupLevels.User), ("locked", GroupLevels.User),
        ("no group", null), ("disabled", null), ("deleted", null), ("missing", null), ("never listed", null),
        ("only the name", null), ("two accounts", null), ("group missing", null), ("HomePort group gone", null), ("blocked by SHIP", null),
    ];

    public static TheoryData<string, string> EnableCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var (state, _) in _enableStates)
        {
            foreach (var way in new[] { "menu", "dialog", "api" })
            {
                cases.Add(state, way);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(EnableCases))]
    public async Task Enabling_never_gives_more_than_ship_gives_now(string state, string way)
    {
        var gives = _enableStates.Single(s => s.State == state).Level;
        int[] levels = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User];
        var ids = levels.ToDictionary(l => l, l => Family($"person{l}"));
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        var helpers = Ship.Group("Helpers", []);
        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, _test.Time);
            var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct);
            settings.Links.Add(new ShipLevelLink { GroupId = GroupLevels.CoAdmin, ShipGroupId = helpers });
            await store.SaveAsync(ShipDirectorySettings.Section, settings, Ct);
            return true;
        });
        Assert.Null(await TurnOnAsync(boss, ready: true));
        await ReadAsync();

        // Following made the accounts. Then an Admin disabled them long ago, with a session and a token left over.
        var users = await _test.WithDbAsync(db => db.Users.AsNoTracking().Where(u => u.Username.StartsWith("person")).ToDictionaryAsync(u => u.Username, Ct));
        var tokens = new Dictionary<int, string>();
        foreach (var level in levels)
        {
            var user = users[$"person{level}"];
            var token = tokens[level] = HomePort.Web.ApiTokens.ApiTokenRules.Generate();
            await _test.WithDbAsync(async db =>
            {
                db.ApiTokens.Add(new ApiToken { Name = "script", TokenHash = ApiToken.HashOf(token), Scopes = HomePort.Web.ApiTokens.ApiTokenScopes.Format(["read", "users"]), UserId = user.Id, Created = Now, Expires = Now.AddDays(1) });
                db.Sessions.Add(new Session { Id = $"old-{level}", UserId = user.Id, Created = Now, LastSeen = Now, Expires = Now.AddDays(1) });
                await db.SaveChangesAsync(Ct);
                return await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, level), Ct);
            });
            Assert.Equal(level == GroupLevels.Admin, await CallAsync(token) == System.Net.HttpStatusCode.OK);
            await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true), Ct));
        }

        var all = ids.Values.ToList();
        var accounts = users.Values.Select(u => u.Id).ToList();
        void Put(Guid? group)
        {
            Members(_familyGroup, group == _familyGroup ? _family : _family.Except(all));
            Members(_adminGroup, group == _adminGroup ? [_bossId, .. all] : [_bossId]);
            Members(helpers, group == helpers ? all : []);
        }

        switch (state)
        {
            case "Admin":
                Put(_adminGroup);
                break;
            case "Co-Admin":
                Put(helpers);
                break;
            case "User":
                all.ForEach(id => (Item(id)["username"], Item(id)["displayName"], Item(id)["email"]) = ($"new.{Item(id)["username"]}", "New Name", $"{id:N}@example.com"));
                break;
            case "locked":
                all.ForEach(id => Item(id)["locked"] = true);
                break;
            case "no group":
                Put(null);
                break;
            case "disabled":
                all.ForEach(id => Item(id)["enabled"] = false);
                break;
            case "deleted":
                all.ForEach(id => Ship.Items.Remove(Item(id)));
                Put(null);
                break;
            case "missing":
                all.ForEach(id => Ship.Items.Remove(Item(id)));
                Put(null);
                await _test.WithDbAsync(async db =>
                {
                    // Two full answers without them, and SHIP never said why.
                    await ShipCopy.WriteAsync(db, await ShipCopy.CompareAsync(db, Ship.Snapshot(), Now, Ct), Ct);
                    db.ChangeTracker.Clear();
                    await ShipCopy.WriteAsync(db, await ShipCopy.CompareAsync(db, Ship.Snapshot(), Now.AddMinutes(2), Ct), Ct);
                    return true;
                });
                break;
            case "never listed" or "only the name":
                // An id from another directory says nothing about who it is in SHIP.
                await _test.WithDbAsync(async db =>
                {
                    await db.ShipAccounts.Where(a => accounts.Contains(a.UserId)).ExecuteDeleteAsync(Ct);
                    return await db.Users.Where(u => u.Username.StartsWith("person")).ExecuteUpdateAsync(u => u
                        .SetProperty(x => x.DirectoryObjectId, (Guid?)null).SetProperty(x => x.Username, x => state == "only the name" ? x.Username : "stranger" + x.Id), Ct);
                });
                break;
            case "two accounts":
                foreach (var level in levels)
                {
                    var second = await _test.AddUserAsync($"second{level}", GroupLevels.User, change: u => u.Disabled = true);
                    await _test.WithDbAsync(db =>
                    {
                        db.ExternalLogins.Add(Link(OidcPresets.Ship, FakeIdp.Issuer, ids[level], second.Id));
                        return db.SaveChangesAsync(Ct);
                    });
                }

                break;
            case "group missing":
                // They were Admins when it was last there.
                Put(_adminGroup);
                await ReadAsync();
                Ship.Drop(_adminGroup);
                break;
            case "blocked by SHIP":
                await _test.WithDbAsync(db => db.ShipAccounts.Where(a => accounts.Contains(a.UserId)).ExecuteUpdateAsync(a => a.SetProperty(x => x.BlockedReason, ShipReasons.TurnedOff), Ct));
                break;
        }

        if (state is not ("missing" or "blocked by SHIP"))
        {
            await ReadAsync();
        }

        if (state == "HomePort group gone")
        {
            await _test.WithDbAsync(async db =>
            {
                var store = new SettingsStore(db, _test.Time);
                var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct);
                settings.Links.Add(new ShipLevelLink { GroupId = 77, ShipGroupId = helpers });
                await store.SaveAsync(ShipDirectorySettings.Section, settings, Ct);
                return true;
            });
        }

        // Only the saved copy is left to ask.
        Ship.Instead = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        var offered = await _test.WithDbAsync(db => ShipFollower.EnablesAsync(db, _test.Time, Ct));
        using var admin = await _test.SignedInClientAsync(boss);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == boss.Id, Ct);
            foreach (var session in await db.Sessions.AsNoTracking().Where(s => s.UserId == boss.Id && !s.Revoked).Select(s => s.Id).ToListAsync(Ct))
            {
                await SignInProof.RecordAsync(scope.ServiceProvider, session, user, SignInProof.WithSignIn + OidcPresets.Ship, null, Ct);
            }
        }

        foreach (var level in levels)
        {
            var id = users[$"person{level}"].Id;
            var before = await UserAsync(id);
            var code = way switch
            {
                "menu" => (await LetInAsync(boss, id))?.Code,
                "dialog" => (await SaveDisabledAsync(boss, id, false))?.Code,
                _ => await PatchAsync(admin, id),
            };

            var after = await UserAsync(id);
            // What the menu and the dialog show is what the save does.
            Assert.Equal((level, gives is null), (level, offered[id].Why is not null));
            Assert.Equal((level, gives is null ? ShipMode.Code : null), (level, code));
            var gets = gives is { } given ? Math.Max(level, given) : level;
            Assert.Equal((level, gives is null, gets), (level, after.Disabled, after.GroupId));
            Assert.Equal((before.Username, before.DisplayName, before.Email), (after.Username, after.DisplayName, after.Email));
            // An Admin had disabled them, so the token that was left ends with the session.
            Assert.NotEqual(System.Net.HttpStatusCode.OK, await CallAsync(tokens[level]));
            Assert.Equal((level, gives is not null), (level, await _test.WithDbAsync(db => db.ApiTokens.Where(t => t.UserId == id).Select(t => t.Revoked != null).SingleAsync(Ct))));
            if (gives is not null)
            {
                Assert.Equal(0, await OpenSessionsAsync(id));
            }
        }

        async Task<System.Net.HttpStatusCode> CallAsync(string token)
        {
            using var caller = _test.App.CreateClient();
            caller.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var response = await caller.GetAsync(new Uri("/api/admin/v1/users", UriKind.Relative), Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task A_better_level_comes_with_the_next_read_and_signs_them_out()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        Assert.Null(await TurnOnAsync(boss));
        await DisableByHandAsync(boss, user.Id, true);
        Members(_adminGroup, [_bossId, alex]);
        await ReadAsync();

        // A Co-Admin may enable a User, and doesn't make an Admin of them.
        var helper = await _test.AddUserAsync("helper", GroupLevels.CoAdmin);
        Assert.Null(await LetInAsync(helper, user.Id));
        Assert.Equal((GroupLevels.User, false), ((await UserAsync(user.Id)).GroupId, (await UserAsync(user.Id)).Disabled));
        using var client = await _test.SignedInClientAsync(await UserAsync(user.Id));
        Assert.Equal(1, await OpenSessionsAsync(user.Id));

        await ReadAsync();
        Assert.Equal((GroupLevels.Admin, 0), ((await UserAsync(user.Id)).GroupId, await OpenSessionsAsync(user.Id)));

        // And an Admin who was lowered in SHIP meanwhile is still an Admin to a Co-Admin.
        await DisableByHandAsync(boss, user.Id, true);
        Members(_adminGroup, [_bossId]);
        await ReadAsync();
        Assert.NotNull(await LetInAsync(helper, user.Id));
        Assert.True((await UserAsync(user.Id)).Disabled);
    }

    private static async Task<string?> PatchAsync(HttpClient client, int id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri($"/api/admin/v1/users/{id}", UriKind.Relative)) { Content = JsonContent.Create(new { disabled = false }) };
        var page = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        request.Headers.Add("RequestVerificationToken", System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"").Groups[1].Value);
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return response.IsSuccessStatusCode ? null : text.Contains(ShipMode.Code, StringComparison.Ordinal) ? ShipMode.Code : throw new InvalidOperationException(text);
    }

    // Disabled, with the sessions still there.
    private Task<int> OnlyDisableAsync(int id) => _test.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true), Ct));

    private Task<int> OpenSessionsAsync(int id) => _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == id && !s.Revoked, Ct));

    private async Task<AdminError?> LetInAsync(User admin, int id)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var caller = await CallerAsync(admin);
        return await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => UserFormSave.LetInAsync(scope.ServiceProvider, caller, id, unlock: false, _test.Time, Ct), Ct);
    }

    public static TheoryData<string> Orders => ShipRuleCases.OrderNames;

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task The_rules_hold_whatever_the_order(string name)
    {
        var order = ShipRuleCases.GetOrder(name);
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var id = Guid.NewGuid();
        var others = Enumerable.Range(1, 8).Select(i => Family($"other{i}")).ToList();
        if (order.Known)
        {
            Ship.Person("jamie", id: id);
            (order.Level == GroupLevels.Admin ? _admins : _family).Add(id);
        }

        var user = await _test.AddUserAsync("jamie", order.Level, "old.jamie@example.com", u => u.DirectoryObjectId = order.Known ? id : null);
        Assert.Null(await TurnOnAsync(boss));
        Assert.Equal(!order.Known, (await UserAsync(user.Id)).Disabled);
        var on = true;
        foreach (var step in order.Steps)
        {
            switch (step.What)
            {
                case "new without a group" or "new and disabled":
                    Ship.Person("jamie", id: id, enabled: step.What == "new without a group", email: "new.jamie@example.com");
                    break;
                case "in Family" or "in Family, not in Admins":
                    Members(_adminGroup, [_bossId]);
                    Members(_familyGroup, [.. others, id]);
                    break;
                case "in Admins":
                    Members(_adminGroup, [_bossId, id]);
                    break;
                case "without a group":
                    Members(_adminGroup, [_bossId]);
                    Members(_familyGroup, others);
                    break;
                case "disabled" or "enabled":
                    Item(id)["enabled"] = step.What == "enabled";
                    break;
                case "disabled with three others":
                    foreach (var gone in others.Take(3).Append(id))
                    {
                        Item(gone)["enabled"] = false;
                    }

                    break;
                case "ticked":
                    Assert.Null(await ApproveAsync(boss, [], [user.Id]));
                    break;
                case "disabled by hand" or "enabled by hand":
                    await DisableByHandAsync(boss, user.Id, step.What == "disabled by hand");
                    break;
                case "off, keep" or "off, put back":
                    Assert.Null(await TurnOffAsync(boss, step.What == "off, keep" ? null : await UndoRowsAsync()));
                    on = false;
                    break;
                case "on" or "on, ticked" or "on, not named":
                    // Whoever is blocked, and could get in, is named beforehand. Without access in SHIP there's nothing to ask yet.
                    var named = (await PlanAsync()).Rows.Single(r => r.AccountId == user.Id);
                    Assert.Equal((step.What != "on, not named", false), (named.NeedsTick, named.MustTick));
                    Assert.Null(await TurnOnAsync(boss, ready: true, ticks: step.What == "on, ticked" ? [user.Id] : []));
                    on = true;
                    break;
                case "not enabled by hand":
                    Assert.Equal(ShipMode.Code, (await SaveDisabledAsync(boss, user.Id, false))?.Code);
                    break;
                case "read again":
                    break;
                default:
                    Assert.Fail(step.What);
                    break;
            }

            if (on)
            {
                await ReadAsync();
            }

            var now = await UserAsync(user.Id);
            Assert.Equal((step.What, step.Level), (step.What, now.Disabled ? null : now.GroupId));
            var state = await StateAsync();
            Assert.Equal((step.What, step.Asks), (step.What, state.Matches.Contains(user.Id)));
            if (step.Asks)
            {
                Assert.Equal((null, "old.jamie@example.com"), (await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == user.Id).Select(a => a.ShipId).SingleAsync(Ct)), now.Email));
                Assert.NotEmpty(await AuditAsync(ShipFollower.MatchAction));
                // What an Admin needs to tell the two apart.
                var asked = (await _test.WithDbAsync(db => ShipFollower.LookAsync(db, new SettingsStore(db, _test.Time), Now, ShipApproval.None, Ct))).Matches.Single();
                Assert.Equal("The account in HomePort: old.jamie@example.com, never signed in. The person in SHIP: jamie, new.jamie@example.com.", asked.Compare);
                Assert.Null(await SignInAsync(id, "jamie"));
            }
        }
    }

    [Fact]
    public async Task Turning_it_on_ends_every_sign_in_that_isnt_with_this_ship()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var users = new Dictionary<string, User>();
        var sam = Family("sam");
        var robin = Family("robin");
        var casey = Family("casey");
        foreach (var name in new[] { "alex", "kim", "sam", "robin", "taylor", "casey" })
        {
            users[name] = await AccountAsync(name, GroupLevels.User, name == "alex" ? alex : name == "sam" ? sam : name == "robin" ? robin : name == "casey" ? casey : Family(name));
        }

        await ReadyAsync(boss);
        var caller = await CallerAsync(boss);
        var local = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct));
        string Add(HomePortDb db, User user, string id, string? method, DateTime created)
        {
            db.Sessions.Add(new Session { Id = id, UserId = user.Id, Created = created, LastSeen = created, Expires = Now.AddDays(300), Method = method });
            return id;
        }

        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(Link(OidcPresets.Ship, FakeIdp.Issuer, alex, users["alex"].Id));
            db.ExternalLogins.Add(Link(OidcPresets.Ship, FakeIdp.Issuer, casey, users["casey"].Id));
            Add(db, users["casey"], "casey-ship", "oidc:ship", Now.AddMinutes(5));
            db.ExternalLogins.Add(Link(OidcPresets.Ship, "https://old.example.com", Guid.NewGuid(), users["kim"].Id));
            Add(db, users["alex"], "alex-ship", "oidc:ship", Now.AddMinutes(5));
            Add(db, users["alex"], "alex-password", "local", Now);
            Add(db, users["kim"], "kim-old-ship", "oidc:ship", Now);
            Add(db, users["sam"], "sam-other", "oidc:keycloak", Now);
            Add(db, users["robin"], "robin-imported", null, Now);
            Add(db, users["taylor"], "taylor-password", "local", Now);
            Add(db, local, "local", "local", Now);
            Add(db, boss, "boss-elsewhere", "local", Now);
            Add(db, boss, "boss-here", "local", Now);
            return await db.SaveChangesAsync(Ct);
        });
        caller = caller with { SessionId = "boss-here" };

        // robin and casey become Admins, which ends their sessions by itself, casey's from SHIP too. sam loses access and taylor is locked: neither can sign in again.
        Members(_adminGroup, [_bossId, robin, casey]);
        Members(_familyGroup, _family.Where(f => f != sam));
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == users["taylor"].Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Locked, true), Ct));

        var plan = await PlanAsync();
        Assert.Equal(4, ShipSwitch.SignedOut(plan, new HashSet<int>(), await _test.WithDbAsync(db => ShipSwitch.SignedInAsync(db, FakeIdp.Issuer, Now, Ct)), caller.Id));
        Assert.Null(await ShipSwitch.TurnOnAsync(_test.Scopes, caller, _test.Time, ShipSwitch.Fingerprint(plan), new HashSet<int>(), new HashSet<string>(), null, Ct));
        Assert.Contains("4 people have to sign in again", Assert.Single(await AuditAsync(ShipSwitch.OnAction)).Detail, StringComparison.Ordinal);

        var left = await _test.WithDbAsync(db => db.Sessions.AsNoTracking().Where(s => !s.Revoked).ToDictionaryAsync(s => s.Id, s => s.Expires, Ct));
        Assert.Equal(["alex-ship", "boss-here", "local"], left.Keys.Where(k => k.Contains('-', StringComparison.Ordinal) || k == "local").Order(StringComparer.Ordinal));
        Assert.InRange(left["boss-here"], Now.AddHours(23), Now.AddDays(1));
        Assert.True(left["local"] > Now.AddDays(200));

        // Turning it off ends nobody's sign-in with SHIP.
        Assert.Null(await TurnOffAsync(boss, null));
        Assert.False(await _test.WithDbAsync(db => db.Sessions.Where(s => s.Id == "alex-ship").Select(s => s.Revoked).SingleAsync(Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_cant_be_turned_on_while_sign_in_with_ship_is_off(bool everything)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, _test.Time);
            if (everything)
            {
                var all = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
                all.Enabled = false;
                await store.SaveAsync(OidcSettings.Section, all, Ct);
            }
            else
            {
                var ship = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct);
                ship.Enabled = false;
                await store.SaveAsync(OidcProviderSettings.SectionFor(OidcPresets.Ship), ship, Ct);
            }

            return true;
        });

        Assert.Contains("switched off", (await TurnOnAsync(boss, ready: true))!.Message, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
    }

    [Theory]
    [InlineData("keycloak")]
    [InlineData("password")]
    public async Task A_sign_in_that_is_being_saved_while_its_turned_on_ends_too(string way)
    {
        const string username = "sam";
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var sam = await AccountAsync(username, GroupLevels.User, Family(username));
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == sam.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, UserRules.HashPassword(sam, Password)), Ct));
        await ReadyAsync(boss);
        // At another address, or it would count as SHIP itself.
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl += "?realm=other");
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sam-there", UserId = sam.Id, Linked = Now });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims = FakeIdp.Person("sam-there", username, null);
        var seen = ShipSwitch.Fingerprint(await PlanAsync());
        var caller = await CallerAsync(boss);
        AdminError? refused = null;
        var turnedOn = false;
        async Task TurnOnAsync()
        {
            turnedOn = true;
            refused = await ShipSwitch.TurnOnAsync(_test.Scopes, caller, _test.Time, seen, new HashSet<int>(), new HashSet<string>(), null, Ct);
        }

        _test.SignIns.Clear();
        if (way == "password")
        {
            _test.Saves.Before = e => !turnedOn && e.Context!.ChangeTracker.Entries<Session>().Any(s => s.State == EntityState.Added) ? TurnOnAsync() : Task.CompletedTask;
        }
        else
        {
            // Single sign-on saves its session in the write lock, which turning it on waits for. So it comes right before:
            // after the account (1) and the group (2).
            var writes = 0;
            _test.Writes.Before = () => !turnedOn && ++writes == 3 ? TurnOnAsync() : Task.CompletedTask;
        }

        using var client = _test.Client();
        using var response = way == "keycloak" ? await _test.SignInAsync(client)
            : await client.PostAsJsonAsync(new Uri("/api/v2/login", UriKind.Relative), new { username, password = Password }, Ct);

        Assert.True(turnedOn);
        Assert.Null(refused);
        Assert.Empty(_test.SignIns);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == sam.Id).Select(s => s.Revoked).SingleAsync(Ct)));
        Assert.Equal(401, await GateAsync(client, GroupLevels.User));
    }

    [Theory]
    [InlineData("mfa", false, true, true)]
    [InlineData("pwd", false, true, false)]
    [InlineData(null, false, true, false)]
    [InlineData(null, true, true, true)]
    [InlineData(null, false, false, true)]
    public async Task It_cant_be_turned_on_when_admins_need_a_second_step_nobody_can_ask_for(string? listed, bool hasCode, bool needed, bool works)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => p.TwoFactor = needed ? OidcProviderSettings.TwoFactorAdmins : OidcProviderSettings.TwoFactorNone);
        if (listed is not null)
        {
            _test.Idp.Discovery["acr_values_supported"] = new[] { listed };
        }

        if (hasCode)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(boss.Id), Totp.NewSecret(), Ct);
        }

        var error = await TurnOnAsync(boss, ready: true);

        Assert.Equal(works, error is null);
        Assert.Equal(works, await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
        if (!works)
        {
            Assert.Contains("too old to be asked for one, so no Admin would get in", error!.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(OidcProviderSettings.TwoFactorAdmins, "second, newboss (no HomePort account yet), helper")]
    [InlineData(OidcProviderSettings.TwoFactorEveryone, "second, newboss (no HomePort account yet), helper, sam")]
    public async Task Whoever_an_old_ship_would_keep_out_is_named_and_an_admin_has_to_say_they_know(string rule, string names)
    {
        var second = Ship.Person("second");
        var helper = Ship.Person("helper");
        _admins.AddRange([second, Ship.Person("newboss")]);
        var sam = Family("sam");
        var coded = Family("coded");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await AccountAsync("second", GroupLevels.Admin, second);
        await AccountAsync("sam", GroupLevels.User, sam);
        var withCode = await AccountAsync("coded", GroupLevels.User, coded);
        await AccountAsync("helper", GroupLevels.CoAdmin, helper);
        await ReadyAsync(boss);
        var helpers = Ship.Group("Helpers", [helper]);
        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, _test.Time);
            var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct);
            settings.Links.Add(new ShipLevelLink { GroupId = GroupLevels.CoAdmin, ShipGroupId = helpers });
            await store.SaveAsync(ShipDirectorySettings.Section, settings, Ct);
            return true;
        });
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => p.TwoFactor = rule);
        foreach (var user in new[] { boss, withCode })
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp.NewSecret(), Ct);
        }

        var plan = await PlanAsync();
        var only = await _test.WithDbAsync(db => ShipMode.OnlyByCodeAsync(db, FakeIdp.Issuer, Ct));
        var step = ShipSwitch.Steps(new ShipReadiness(null, null, Ship.Snapshot(), true, true, plan, new HashSet<int>(), boss.Id, false) { OnlyByCode = only }).Single(s => s.Kind == ShipStepKind.SecondStep);

        // The most powerful first. Within a level, whoever can set up a code now, because they have an account.
        Assert.Equal(names.Split(", "), step.Who);
        Assert.Contains("People who need a second step", (await TurnOnAsync(boss, ready: true))!.Message, StringComparison.Ordinal);
        // Said about somebody else, so it doesn't count.
        Assert.NotNull(await TurnOnAsync(boss, ready: true, known: [(step with { Who = ["somebody"] }).Key]));
        Assert.Null(await TurnOnAsync(boss, ready: true, known: [step.Key]));
    }

    [Theory]
    [InlineData("oidc:ship", -1, false)]
    [InlineData("oidc:ship", 1, true)]
    [InlineData("oidc:keycloak", -1, true)]
    [InlineData("ldap", null, true)]
    [InlineData(null, null, true)]
    public async Task The_page_says_the_same_about_the_admins_own_session_as_turning_it_on_does(string? method, int? linkedHours, bool cut)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        var caller = await CallerAsync(boss);
        var until = Now.AddDays(30);
        await _test.WithDbAsync(async db =>
        {
            if (linkedHours is { } hours)
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = OidcPresets.Ship, Issuer = FakeIdp.Issuer, Subject = _bossId.ToString(), UserId = boss.Id, Linked = Now.AddHours(hours) });
            }

            await db.SaveChangesAsync(Ct);
            return await db.Sessions.Where(s => s.Id == caller.SessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, method).SetProperty(x => x.Expires, until), Ct);
        });

        Assert.Equal(cut, await _test.WithDbAsync(db => ShipSwitch.IsCutAsync(db, FakeIdp.Issuer, caller.SessionId, Ct)));
        Assert.Null(await ShipSwitch.TurnOnAsync(_test.Scopes, caller, _test.Time, ShipSwitch.Fingerprint(await PlanAsync()), new HashSet<int>(), new HashSet<string>(), null, Ct));
        Assert.Equal(cut, await _test.WithDbAsync(db => db.Sessions.Where(s => s.Id == caller.SessionId).Select(s => s.Expires).SingleAsync(Ct)) < until);
    }

    [Fact]
    public async Task It_cant_be_turned_on_while_an_import_runs()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        var dataPath = _test.App.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath;

        using (HomePort.Import.OrganizrImport.AcquireLock(dataPath))
        {
            var error = await TurnOnAsync(boss, ready: true);
            Assert.Contains("An import from Organizr is running", error!.Message, StringComparison.Ordinal);
            Assert.False(await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
        }

        Assert.Null(await TurnOnAsync(boss, ready: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_import_that_began_just_before_it_was_turned_on_saves_nothing(bool turnedOn)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        using var organizr = new OrganizrFixture();
        await using var scope = _test.App.Services.CreateAsyncScope();
        // Past the first check, which says no before anything is read.
        var importer = HomePort.Web.Import.ImportRunner.Create(scope.ServiceProvider);
        if (turnedOn)
        {
            Assert.Null(await TurnOnAsync(boss, ready: true));
        }

        var before = await _test.WithDbAsync(db => db.Users.CountAsync(Ct));
        var dataPath = scope.ServiceProvider.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath;
        var error = await Record.ExceptionAsync(() => importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, dataPath, new HomePort.Import.ImportOptions { IncludeSessions = true }, Ct));

        Assert.Equal(turnedOn, error is HomePort.Import.ImportException { Message: ShipMode.NoImport });
        Assert.Equal(turnedOn, before == await _test.WithDbAsync(db => db.Users.CountAsync(Ct)));
    }

    [Fact]
    public async Task An_admin_locked_in_ship_is_told_and_has_to_say_they_know()
    {
        var alex = Ship.Person("alex");
        _admins.Add(alex);
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await AccountAsync("alex", GroupLevels.Admin, alex);
        await ReadyAsync(boss);
        var caller = await CallerAsync(boss);
        Item(_bossId)["locked"] = true;
        var plan = await PlanAsync();
        ShipStep Step(params string[] known) =>
            ShipSwitch.Steps(new ShipReadiness(null, null, Ship.Snapshot(), true, true, plan, new HashSet<int>(), boss.Id, false) { Known = known.ToHashSet() }).Single(s => s.Kind == ShipStepKind.You);
        var key = Step().Key;
        ShipStep You(bool knows) => knows ? Step(key) : Step();

        Assert.Equal((true, true), (You(false).Todo is not null, You(false).Warning is not null));
        // Still yellow once they said so.
        Assert.Equal((false, true), (You(true).Todo is not null, You(true).Warning is not null));

        async Task<AdminError?> OnAsync(bool knows) => await ShipSwitch.TurnOnAsync(_test.Scopes, caller, _test.Time, ShipSwitch.Fingerprint(plan), new HashSet<int>(), new HashSet<string>(knows ? [key] : []), null, Ct);
        Assert.Contains("You stay an Admin", (await OnAsync(false))!.Message, StringComparison.Ordinal);
        Assert.Null(await OnAsync(true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_admin_who_gets_in_with_ship_cant_be_a_locked_one(bool inShip)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await ReadyAsync(boss);
        Item(_bossId)["locked"] = inShip;
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == boss.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Locked, !inShip), Ct));
        var local = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct));

        Assert.Contains("boss is locked", (await TurnOnAsync(local, ready: true))!.Message, StringComparison.Ordinal);

        Item(_bossId)["locked"] = false;
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == boss.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Locked, false), Ct));
        Assert.Null(await TurnOnAsync(local, ready: true));
    }

    [Fact]
    public async Task A_new_person_gets_an_old_blocked_account_only_when_an_admin_says_so()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var old = await _test.AddUserAsync("jamie", GroupLevels.User, "old.jamie@example.com");
        Assert.Null(await TurnOnAsync(boss));
        Assert.True((await UserAsync(old.Id)).Disabled);

        var jamie = Family("jamie", "new.jamie@example.com");
        Members(_familyGroup, _family);
        await ReadAsync();
        await ReadAsync();

        var after = await UserAsync(old.Id);
        Assert.Equal((true, "old.jamie@example.com"), (after.Disabled, after.Email));
        Assert.Null(await SignInAsync(jamie, "jamie"));
        Assert.Contains("'jamie'", Assert.Single(await AuditAsync(ShipFollower.MatchAction)).Detail, StringComparison.Ordinal);

        Assert.Null(await ApproveAsync(boss, [], [old.Id]));
        after = await UserAsync(old.Id);
        Assert.Equal((false, "new.jamie@example.com"), (after.Disabled, after.Email));
        Assert.Equal((old.Id, GroupLevels.User), await SignInAsync(jamie, "jamie"));
    }

    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.User)]
    public async Task Ticking_a_disabled_account_only_links_it_and_enabling_is_a_second_step(int had)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var jamie = Family("jamie", "new.jamie@example.com");
        var old = await _test.AddUserAsync("jamie", had, "old.jamie@example.com", u => u.Disabled = true);
        Assert.Null(await TurnOnAsync(boss));
        // Nobody's in SHIP, so there's nothing to ask.
        var other = await _test.AddUserAsync("nobody", GroupLevels.User, change: u => u.Disabled = true);
        await ReadAsync();
        await ReadAsync();

        Assert.Equal([old.Id], (await StateAsync()).Matches);
        Assert.Single(await AuditAsync(ShipFollower.MatchAction));
        Assert.Contains("tick them under", (await SaveDisabledAsync(boss, old.Id, false))!.Message, StringComparison.Ordinal);
        Assert.Equal(ShipSwitch.LooksDifferent, (await ApproveAsync(boss, [], [other.Id]))?.Message);
        Assert.NotNull(await ApproveAsync(await _test.AddUserAsync("helper", GroupLevels.CoAdmin), [], [old.Id]));
        Assert.Null(await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == old.Id).Select(a => a.ShipId).SingleOrDefaultAsync(Ct)));

        Assert.Null(await ApproveAsync(boss, [], [old.Id]));
        for (var read = 0; read < 2; read++)
        {
            var linked = await UserAsync(old.Id);
            Assert.Equal((true, had, "old.jamie@example.com"), (linked.Disabled, linked.GroupId, linked.Email));
            var tie = await _test.WithDbAsync(db => db.ShipAccounts.AsNoTracking().SingleAsync(a => a.UserId == old.Id, Ct));
            Assert.Equal((jamie, null, true), (tie.ShipId!.Value, tie.BlockedReason, tie.BeforeDisabled));
            Assert.Empty((await StateAsync()).Matches);
            Assert.Null(await SignInAsync(jamie, "jamie"));
            await ReadAsync();
        }

        Assert.Equal(ShipSwitch.LooksDifferent, (await ApproveAsync(boss, [], [old.Id]))?.Message);
        Assert.Null(await SaveDisabledAsync(boss, old.Id, false));
        var back = await UserAsync(old.Id);
        Assert.Equal((false, GroupLevels.User), (back.Disabled, back.GroupId));
        Assert.Equal((old.Id, GroupLevels.User), await SignInAsync(jamie, "jamie"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tick_stands_for_the_account_and_the_person_shown_with_it(bool disabledByHand)
    {
        var (boss, jamie, old) = await WaitingAsync(disabledByHand);
        var robin = Family("robin", "robin@example.com");
        var second = await _test.AddUserAsync("robin", GroupLevels.User, "old.robin@example.com", u => u.Disabled = true);
        Members(_familyGroup, _family);
        await ReadAsync();
        var shown = await ShownAsync(old.Id, second.Id);
        Assert.Equal([jamie, robin], shown.Select(t => t.ShipId));

        Item(jamie)["username"] = "jamie.former";
        var other = Family("jamie", "other.jamie@example.com");
        Members(_familyGroup, _family);
        await ReadAsync();
        await ReadAsync();

        // One that changed stops the whole list.
        Assert.Equal(ShipSwitch.SomebodyChanged, (await ApproveShownAsync(boss, [], shown))?.Message);
        int[] both = [old.Id, second.Id];
        Assert.Empty(await _test.WithDbAsync(db => db.ShipAccounts.Where(a => both.Contains(a.UserId) && a.ShipId != null).ToListAsync(Ct)));
        Assert.True((await UserAsync(old.Id)).Disabled);
        Assert.Null(await SignInAsync(other, "jamie"));
        Assert.Empty(await AuditAsync(ShipSwitch.ApprovedAction));
        // Applying it goes by the person too, whoever asks.
        await _test.WithDbAsync(async db =>
        {
            await AdminWrite.RunAsync(db, async () =>
            {
                await ShipFollower.ApplyAsync(db, new SettingsStore(db, _test.Time), Now, new ShipApproval([], [shown[0]]), Ct);
                return null;
            }, Ct);
            return true;
        });
        Assert.Null(await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == old.Id).Select(a => a.ShipId).SingleOrDefaultAsync(Ct)));

        var again = await ShownAsync(old.Id);
        Assert.Equal(other, again[0].ShipId);
        Assert.Null(await ApproveShownAsync(boss, [], again));
        Assert.Equal(other, await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == old.Id).Select(a => a.ShipId).SingleAsync(Ct)));
        Assert.Contains($"'jamie' is {other} in SHIP", Assert.Single(await AuditAsync(ShipSwitch.ApprovedAction)).Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_display_name_doesnt_undo_a_tick(bool disabledByHand)
    {
        var (boss, jamie, old) = await WaitingAsync(disabledByHand);
        var shown = await ShownAsync(old.Id);
        Item(jamie)["displayName"] = "Jamie Example";
        await ReadAsync();

        var row = (await _test.WithDbAsync(db => ShipFollower.LookAsync(db, new SettingsStore(db, _test.Time), Now, ShipApproval.None, Ct))).Matches.Single();
        Assert.Contains("Jamie Example (jamie), new.jamie@example.com", row.Compare, StringComparison.Ordinal);
        Assert.Null(await ApproveShownAsync(boss, [], shown));
        Assert.Equal(jamie, await _test.WithDbAsync(db => db.ShipAccounts.Where(a => a.UserId == old.Id).Select(a => a.ShipId).SingleAsync(Ct)));
        Assert.Single(await AuditAsync(ShipFollower.MatchAction));
    }

    [Fact]
    public async Task Turning_it_on_goes_by_the_person_on_the_page_too()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var jamie = Ship.Person("jamie", email: "new.jamie@example.com");
        _admins.Add(jamie);
        var old = await _test.AddUserAsync("jamie", GroupLevels.Admin, "old.jamie@example.com");
        await ReadyAsync(boss);
        Assert.Equal(jamie, Assert.Single((await PlanAsync()).Rows, r => r.MustTick).ShipId);
        var seen = ShipSwitch.Fingerprint(await PlanAsync());

        Item(jamie)["username"] = "jamie.former";
        Members(_adminGroup, [_bossId, jamie, Ship.Person("jamie", email: "other.jamie@example.com")]);

        Assert.Equal(ShipSwitch.LooksDifferent, (await TurnOnAsync(boss, seen, ticks: [old.Id]))?.Message);
        Assert.Empty(await _test.WithDbAsync(db => db.ShipAccounts.ToListAsync(Ct)));
    }

    [Fact]
    public async Task What_an_earlier_version_noted_still_counts_and_another_person_is_new()
    {
        var (_, jamie, old) = await WaitingAsync(true);
        Assert.Single(await AuditAsync(ShipFollower.MatchAction));
        var state = await StateAsync();
        Assert.Equal([new ShipTick(old.Id, jamie)], state.MatchedPeople);
        // As it was saved before: only the accounts.
        await _test.WithDbAsync(async db =>
        {
            await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectoryState.Section, new { state.Issuer, state.Cursor, state.CursorAt, state.SnapshotAt, state.Held, state.Matches, state.Frozen }, Ct);
            return await db.SaveChangesAsync(Ct);
        });
        state = await StateAsync();
        Assert.Equal([old.Id], state.Matches);
        Assert.Empty(state.MatchedPeople);

        await ReadAsync();
        Assert.Equal([new ShipTick(old.Id, jamie)], (await StateAsync()).MatchedPeople);
        Assert.Single(await AuditAsync(ShipFollower.MatchAction));

        Item(jamie)["username"] = "jamie.former";
        var other = Family("jamie", "other.jamie@example.com");
        await ReadAsync();
        await ReadAsync();
        Assert.Equal([new ShipTick(old.Id, other)], (await StateAsync()).MatchedPeople);
        Assert.Equal(2, (await AuditAsync(ShipFollower.MatchAction)).Count);
    }

    // An account that waits for an Admin: disabled by hand, or nobody's in SHIP when it was turned on.
    private async Task<(User Boss, Guid Jamie, User Old)> WaitingAsync(bool disabledByHand)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var old = await _test.AddUserAsync("jamie", GroupLevels.User, "old.jamie@example.com", u => u.Disabled = disabledByHand);
        Assert.Null(await TurnOnAsync(boss));
        var jamie = Family("jamie", "new.jamie@example.com");
        Members(_familyGroup, _family);
        await ReadAsync();
        await ReadAsync();
        Assert.Equal([old.Id], (await StateAsync()).Matches);
        return (boss, jamie, old);
    }

    [Fact]
    public async Task Names_homeport_cant_take_arent_tried_again_every_minute()
    {
        var one = Family("one", "same@example.com");
        var two = Family("two", "same@example.com");
        var three = Family("three", "not an address");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        foreach (var (name, id) in new[] { ("one", one), ("two", two), ("three", three) })
        {
            await AccountAsync(name, GroupLevels.User, id);
        }

        Item(three)["displayName"] = new string('x', 201);
        Assert.Null(await TurnOnAsync(boss));

        var following = await _test.WithDbAsync(db => ShipFollower.LookAsync(db, new SettingsStore(db, _test.Time), Now, ShipApproval.None, Ct));
        Assert.Empty(following.Work);
        Assert.False(following.HeldChanged);
    }

    [Fact]
    public async Task The_last_admin_from_ship_never_goes_by_itself()
    {
        var (boss, _) = await FamilyOfAsync(3);
        Members(_adminGroup, []);
        _family.Add(_bossId);
        Members(_familyGroup, _family);
        await ReadAsync();

        Assert.Equal(GroupLevels.Admin, (await UserAsync(boss.Id)).GroupId);
        Assert.Equal([new ShipHeldLoss(boss.Id, GroupLevels.User)], (await StateAsync()).Held);
        // Nor by the Admin's own click.
        Assert.NotNull(await ApproveAsync(boss, [new ShipHeldLoss(boss.Id, GroupLevels.User)]));
    }

    [Fact]
    public async Task A_new_admin_from_ship_signs_in_again_and_is_named_in_the_audit_log()
    {
        var (_, users) = await FamilyOfAsync(1);
        var user = users[0].User;
        await _test.SignedInClientAsync(user);
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        await Confirmed.ForHoursAsync(_test.App.Services, new CurrentUser(user.Id, user.Username, user.GroupId, session), Ct);
        _admins.Add(users[0].Id);
        Members(_adminGroup, _admins);
        await ReadAsync();

        // A change from SHIP ends what they confirmed, also if the session were kept.
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Ct));
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session));
            Assert.NotNull(await SignInProof.RequireAsync(call, ConfirmGroup.Apps, null, "test-code", Ct));
        }

        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));

        Assert.Equal(GroupLevels.Admin, (await UserAsync(user.Id)).GroupId);
        Assert.Equal(0, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == user.Id && !s.Revoked, Ct)));
        Assert.Contains(await AuditAsync("user.update"), a => a.Detail!.Contains("group 4 to 0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_that_is_taken_here_stays_and_nothing_goes_to_the_wrong_account()
    {
        var (_, users) = await FamilyOfAsync(2);
        Item(users[0].Id)["username"] = users[1].User.Username;
        Item(users[1].Id)["username"] = "someone.new";
        await ReadAsync();
        await ReadAsync();

        // The second gives the name up, then the first gets it.
        Assert.Equal("someone.new", (await UserAsync(users[1].User.Id)).Username);
        Assert.Equal(users[1].User.Username, (await UserAsync(users[0].User.Id)).Username);
    }

    [Fact]
    public async Task The_entry_about_a_new_name_has_the_account_and_its_name_apart()
    {
        var (_, users) = await FamilyOfAsync(1);
        Item(users[0].Id)["username"] = "o'brien";
        await ReadAsync();
        Item(users[0].Id)["username"] = "someone.new";
        await ReadAsync();

        // The security alerts go by these, so a name in the text can hold anything.
        Assert.Contains(await AuditAsync("user.attributes"), a => (a.UserId, a.Username) == (users[0].User.Id, "someone.new") && a.Detail == $"User {users[0].User.Id} 'someone.new': username from SHIP; was 'o'brien'");
    }

    [Fact]
    public async Task The_local_account_is_never_touched()
    {
        var (_, _) = await FamilyOfAsync(1);
        Ship.Person("rescue", enabled: false);
        await ReadAsync();

        var local = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct));
        Assert.Equal((GroupLevels.Admin, false), (local.GroupId, local.Disabled));
        Assert.False(await _test.WithDbAsync(db => db.ShipAccounts.AnyAsync(a => a.UserId == local.Id, Ct)));
    }

    [Fact]
    public async Task An_admins_address_is_put_back_by_who_asked_for_it_and_not_by_a_sync()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId, "old.boss@example.com");
        Assert.Null(await TurnOnAsync(boss));
        await ReadAsync();
        Assert.Equal("boss@example.com", (await UserAsync(boss.Id)).Email);

        Assert.Null(await TurnOffAsync(boss, await UndoRowsAsync()));

        Assert.Equal("old.boss@example.com", (await UserAsync(boss.Id)).Email);
        var who = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == AdminEmailChanges.Action).OrderBy(a => a.Id).Select(a => a.Username).ToListAsync(Ct));
        Assert.Equal([null, "boss"], who);
    }

    [Fact]
    public async Task Put_back_as_before_does_that_and_leaves_who_ship_blocked_disabled()
    {
        var alex = Family("alexandra", "new@example.com");
        var robin = Family("robin");
        var kim = Family("kim");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var alexUser = await AccountAsync("alex", GroupLevels.PowerUser, alex, "old@example.com");
        var robinUser = await AccountAsync("robin", GroupLevels.User, robin);
        var stranger = await _test.AddUserAsync("stranger", GroupLevels.User);
        Assert.Null(await TurnOnAsync(boss));
        Item(robin)["enabled"] = false;
        await ReadAsync();
        Assert.True((await UserAsync(robinUser.Id)).Disabled);

        var rows = await UndoRowsAsync();
        Assert.Equal([robinUser.Id], rows.Where(r => r.Choice).Select(r => r.UserId));
        Assert.Null(await TurnOffAsync(boss, rows));

        var back = await UserAsync(alexUser.Id);
        Assert.Equal(("alex", "old@example.com", GroupLevels.PowerUser), (back.Username, back.Email, back.GroupId));
        Assert.False((await UserAsync(stranger.Id)).Disabled);
        Assert.True((await UserAsync(robinUser.Id)).Disabled);
        Assert.True(await _test.WithDbAsync(db => db.Users.Where(u => u.DirectoryObjectId == kim).Select(u => u.Disabled).SingleAsync(Ct)));
        Assert.Equal(0, await _test.WithDbAsync(db => db.ShipPeople.CountAsync(Ct)));
        // Only who stays blocked because of SHIP is remembered, and who was nobody's there.
        Assert.Equal([null, ShipReasons.Disabled, ShipReasons.TurnedOff], (await _test.WithDbAsync(db => db.ShipAccounts.Select(a => a.BlockedReason).ToListAsync(Ct))).Order());
    }

    [Fact]
    public async Task An_admin_still_in_with_a_password_is_told_to_sign_in_with_SHIP_to_confirm()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        await _test.WithDbAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = "boss-password", UserId = boss.Id, Created = Now, LastSeen = Now, Expires = Now.AddHours(1), Method = "local" });
            return await db.SaveChangesAsync(Ct);
        });
        var caller = new CurrentUser(boss.Id, boss.Username, boss.GroupId, "boss-password");
        Assert.NotEqual(SignInProof.NeedsShip, await RefusedAsync());

        Assert.Null(await TurnOnAsync(boss));
        Assert.Equal(SignInProof.NeedsShip, await RefusedAsync());

        async Task<string?> RefusedAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return (await SignInProof.RequireAsync(AdminCall.ForPage(scope.ServiceProvider, caller), ConfirmGroup.SignIn, null, "test", Ct))?.Message;
        }
    }

    [Fact]
    public async Task Following_SHIP_every_admin_can_confirm_a_change_on_an_admin_page()
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        Assert.Null(await TurnOnAsync(boss));
        await AddLocalAccountAsync();
        var (caller, local) = (await SessionAsync(boss), await SessionAsync(await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct))));

        // Their HomePort password from before doesn't count any more, and the way to go on is SHIP.
        Confirmed.WithPassword(_test.App.Services, caller.SessionId!, (await UserAsync(boss.Id)).SecurityStamp);
        Assert.Equal(SignInProof.NeedsShip, (await ConfirmAsync(caller, null))?.Message);
        Confirmed.WithProvider(_test.App.Services, caller.SessionId!, (await UserAsync(boss.Id)).SecurityStamp, OidcPresets.Ship, FakeIdp.Issuer);
        Assert.Null(await ConfirmAsync(caller, null));

        // The Local account has its code.
        Assert.Equal("stepup.code", (await ConfirmAsync(local, null))?.Code);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var secret = await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(HomePort.Web.Auth.PasswordSignIn.TotpSecretName(local.Id!.Value), Ct);
        Assert.Null(await ConfirmAsync(local, HomePort.Web.Auth.Totp.Code(secret!, HomePort.Web.Auth.Totp.StepAt(_test.Time.GetUtcNow()))));

        async Task<AdminError?> ConfirmAsync(CurrentUser who, string? code)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return await AdminCall.ForPage(scope.ServiceProvider, who).ConfirmAsync(ConfirmGroup.SignIn, Ct, code);
        }

        async Task<CurrentUser> SessionAsync(User user)
        {
            var id = Guid.NewGuid().ToString("N");
            await _test.WithDbAsync(async db =>
            {
                db.Sessions.Add(new Session { Id = id, UserId = user.Id, Created = Now, LastSeen = Now, Expires = Now.AddHours(1), Method = "local" });
                return await db.SaveChangesAsync(Ct);
            });
            return new CurrentUser(user.Id, user.Username, user.GroupId, id);
        }
    }

    [Fact]
    public async Task Keep_everyone_changes_nobody_and_drops_an_admins_copied_password()
    {
        var alex = Family("alex");
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var user = await AccountAsync("alex", GroupLevels.User, alex);
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, "a copy").SetProperty(u => u.PasswordFromDirectory, true), Ct));
        _admins.Add(alex);
        Assert.Null(await TurnOnAsync(boss));

        Assert.Null(await TurnOffAsync(boss, null));

        var after = await UserAsync(user.Id);
        Assert.Equal((GroupLevels.Admin, false, null), (after.GroupId, after.Disabled, after.PasswordHash));
        Assert.False(await _test.WithDbAsync(db => ShipMode.IsOnAsync(db, Ct)));
        Assert.False(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
    }

    [Fact]
    public void Only_clear_names_are_suggested_and_never_the_admins()
    {
        Ship.Group("HomePort Admins", []);
        var co = Ship.Group("HomePort Co-Admins", []);
        var users = Ship.Group("homeport-users", []);
        Ship.Group("HomePort Guests", []);
        Ship.Group("HomePort Guest", []);

        var found = ShipDirectoryAdmin.Suggest(Ship.Snapshot(), [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User, GroupLevels.Guest], []);

        Assert.Equal([new ShipLinkChoice(GroupLevels.CoAdmin, co), new ShipLinkChoice(GroupLevels.User, users)], found);
    }

    private DateTime Now => _test.Time.GetUtcNow().UtcDateTime;

    private static ExternalLogin Link(string provider, string issuer, Guid id, int userId) =>
        new() { Provider = provider, Issuer = issuer, Subject = id.ToString(), UserId = userId, Linked = DateTime.UtcNow };

    private Guid Family(string name, string? email = null)
    {
        var id = Ship.Person(name, email: email);
        _family.Add(id);
        return id;
    }

    private async Task<(int, int)?> SignInAsync(Guid id, string username)
    {
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), username, null);
        _test.SignIns.Clear();
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        return _test.SignIns.SingleOrDefault() is { } signIn ? (signIn.User.Id, signIn.User.GroupId) : null;
    }

    private Task<List<string>> UsersAsync() => _test.WithDbAsync(db =>
        db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => $"{u.Id} {u.Username} {u.GroupId} {u.Disabled} {u.Email} {u.DisplayName}").ToListAsync(Ct));

    private Task<User> AccountAsync(string name, int level, Guid shipId, string? email = null) => _test.AddUserAsync(name, level, email, u => u.DirectoryObjectId = shipId);

    private async Task<(User Boss, List<(Guid Id, User User)> Users)> FamilyOfAsync(int count)
    {
        var boss = await AccountAsync("boss", GroupLevels.Admin, _bossId);
        var users = new List<(Guid, User)>();
        for (var i = 1; i <= count; i++)
        {
            var id = Family($"person{i}");
            users.Add((id, await AccountAsync($"person{i}", GroupLevels.User, id)));
        }

        Assert.Null(await TurnOnAsync(boss));
        return (boss, users);
    }

    private Dictionary<string, object?> Item(Guid id) => Ship.Items.Single(i => (string)i["id"]! == id.ToString());

    private void Members(Guid group, IEnumerable<Guid> members) => Item(group)["members"] = members.ToArray();

    private async Task ReadyAsync(User admin, bool localAccount = true)
    {
        await _test.NoSecondFactorAsync();
        await _test.ConfigureAsync(OidcPresets.Ship);
        _adminGroup = Ship.Group("Admins", [.. _admins]);
        _familyGroup = Ship.Group("Family", [.. _family]);
        if (localAccount)
        {
            await AddLocalAccountAsync();
        }

        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => ShipDirectoryAdmin.SaveAsync(
            scope.ServiceProvider, Confirmed.Caller(scope.ServiceProvider, admin), _test.Time, Ship.Snapshot(), FakeIdp.Issuer,
            [new(GroupLevels.Admin, _adminGroup), new(GroupLevels.User, _familyGroup)], null, Ct), Ct));
    }

    private async Task AddLocalAccountAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), async () => (await HomePort.Web.Auth.LocalAccount.SaveAsync(
            AdminCall.ForCommandLine(scope.ServiceProvider), "rescue", Password, HomePort.Web.Auth.Totp.NewSecret(), null, null, Ct)).Error, Ct));
    }

    private Task<ShipPlan> PlanAsync() => _test.WithDbAsync(async db =>
    {
        var store = new SettingsStore(db, _test.Time);
        var links = (await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct)).Links;
        return ShipPlanner.Plan(Ship.Snapshot(), links, (await ShipDirectoryAdmin.LocalStateAsync(db, store, FakeIdp.Issuer, Now, Ct)).Accounts);
    });

    private async Task<AdminError?> TurnOnAsync(User user, string? seen = null, bool ready = false, int[]? ticks = null, string[]? known = null)
    {
        if (seen is null && !ready)
        {
            await ReadyAsync(user);
        }

        seen ??= ShipSwitch.Fingerprint(await PlanAsync());
        return await ShipSwitch.TurnOnAsync(_test.Scopes, await CallerAsync(user), _test.Time, seen, (ticks ?? []).ToHashSet(), new HashSet<string>(known ?? []), null, Ct);
    }

    private static async Task<int> GateAsync(HttpClient client, int level)
    {
        using var response = await client.GetAsync(new Uri($"/api/v2/auth/{level}", UriKind.Relative), Ct);
        return (int)response.StatusCode;
    }

    private async Task DisableByHandAsync(User admin, int id, bool disabled) => Assert.Null(await SaveDisabledAsync(admin, id, disabled));

    private async Task<AdminError?> SaveDisabledAsync(User admin, int id, bool disabled)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var form = UserForm.From(await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));
        form.Disabled = disabled;
        return await AdminWrite.RunAsync(db, () => UserFormSave.UpdateAsync(db, scope.ServiceProvider.GetRequiredService<MailOutbox>(), new CurrentUser(admin.Id, admin.Username, admin.GroupId, null), id, form, _test.Time, Ct), Ct);
    }

    // What the page shows for these accounts now.
    private async Task<List<ShipTick>> ShownAsync(params int[] users)
    {
        var waiting = (await _test.WithDbAsync(db => ShipFollower.LookAsync(db, new SettingsStore(db, _test.Time), Now, ShipApproval.None, Ct))).Matches;
        return [.. users.Select(id => new ShipTick(id, waiting.FirstOrDefault(r => r.AccountId == id)?.ShipId ?? Guid.Empty))];
    }

    private async Task<AdminError?> ApproveAsync(User user, ShipHeldLoss[] losses, int[]? matches = null) =>
        await ApproveShownAsync(user, losses, await ShownAsync(matches ?? []));

    private async Task<AdminError?> ApproveShownAsync(User user, ShipHeldLoss[] losses, List<ShipTick> ticks)
    {
        var caller = await CallerAsync(user);
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
            () => ShipSwitch.ApproveAsync(scope.ServiceProvider, caller, _test.Time, new ShipApproval(losses, ticks), null, Ct), Ct);
    }

    private Task<List<ShipUndoRow>> UndoRowsAsync() => _test.WithDbAsync(async db =>
        await ShipSwitch.UndoAsync(db, await db.Groups.AsNoTracking().ToListAsync(Ct), new HashSet<int>(), Now, by: null, Ct));

    private async Task<AdminError?> TurnOffAsync(User user, List<ShipUndoRow>? rows)
    {
        var caller = await CallerAsync(user);
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
            () => ShipSwitch.TurnOffAsync(scope.ServiceProvider, caller, _test.Time, rows, new HashSet<int>(), null, Ct), Ct);
    }

    private async Task ReadAsync() => Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));

    private Task<User> UserAsync(int id) => _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));

    private Task<List<AuditEntry>> AuditAsync(string action) => _test.WithDbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == action).ToListAsync(Ct));

    private Task<ShipDirectoryState> StateAsync() => _test.WithDbAsync(db => new SettingsStore(db, _test.Time).GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, Ct));

    private Task<List<string?>> ReasonsAsync(params int[] ids) => _test.WithDbAsync(async db =>
        (await db.ShipAccounts.AsNoTracking().ToListAsync(Ct)).Where(a => ids.Contains(a.UserId)).OrderBy(a => a.UserId).Select(a => a.BlockedReason).ToList());

    private async Task<CurrentUser> CallerAsync(User user)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = Now, LastSeen = Now, Expires = Now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        // They just signed in at SHIP again to confirm it's them, which counts before and while HomePort follows it.
        Confirmed.WithProvider(_test.App.Services, sessionId, user.SecurityStamp, OidcPresets.Ship, FakeIdp.Issuer);
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }
}
