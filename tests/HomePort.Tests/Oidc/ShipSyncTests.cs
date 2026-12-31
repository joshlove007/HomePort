using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>HomePort's copy of SHIP's feed: what's read, what's kept, and what happens when SHIP can't be read.</summary>
public sealed class ShipSyncTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ShipSync Sync => _test.App.Services.GetRequiredService<ShipSync>();

    private FakeShipFeed Ship => _test.Ship;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Off_nothing_is_read()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        Ship.Person("alex");

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Empty(Ship.Requests);
        Assert.Empty((await CopyAsync()).People);
    }

    [Fact]
    public async Task After_the_first_full_answer_only_changes_are_read()
    {
        var alex = Ship.Person("alex", email: "alex@example.com");
        var robin = Ship.Person("robin");
        var sam = Ship.Person("sam");
        var family = Ship.Group("Family", [alex, robin, sam]);
        await StartAsync();

        Ship.Items.Single(i => (string)i["id"]! == alex.ToString())["username"] = "alexandra";
        Ship.Items.Single(i => (string)i["id"]! == robin.ToString())["enabled"] = false;
        Remove(sam);
        var kim = Ship.Person("kim");
        Ship.Items.Single(i => (string)i["id"]! == family.ToString())["members"] = new[] { alex, robin, kim };
        Ship.Requests.Clear();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal(["/oidc/token", "/api/directory/v1/changes"], Ship.Requests.Select(r => r.AbsolutePath));
        var copy = await CopyAsync();
        Assert.Equal(["alexandra", "kim", "robin", "sam"], copy.People.Values.Select(p => p.Username).Order());
        Assert.Equal((false, false), (copy.People[robin].Enabled, copy.People[robin].Removed));
        Assert.Equal((false, true), (copy.People[sam].Enabled, copy.People[sam].Removed));
        Assert.Equal(new[] { alex, robin, kim }.Order(), copy.Groups[family].Members.Order());
    }

    [Fact]
    public async Task Nothing_new_writes_nothing()
    {
        Ship.Person("alex");
        await StartAsync();
        var before = await _test.WithDbAsync(db => db.Settings.AsNoTracking().Select(s => s.Updated).MaxAsync(Ct));

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal(before, await _test.WithDbAsync(db => db.Settings.AsNoTracking().Select(s => s.Updated).MaxAsync(Ct)));
        // Fresh enough for somebody signing in right now.
        Ship.Requests.Clear();
        Assert.True(await Sync.ReadAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Empty(Ship.Requests);
    }

    [Fact]
    public async Task Missing_from_one_full_answer_isnt_enough_but_two_are()
    {
        var alex = Ship.Person("alex");
        var robin = Ship.Person("robin");
        await StartAsync();

        // A SHIP that was restarted knows no cursor, so it can't say that Robin is gone.
        Remove(robin);
        Ship.ForgetCursors();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.True((await CopyAsync()).People[robin].Enabled);

        // Straight away is too soon.
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Contains(robin, (await CopyAsync()).People.Keys);

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal([alex], (await CopyAsync()).People.Keys);

        // And back again.
        Ship.Person("robin", id: robin);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.True((await CopyAsync()).People[robin].Enabled);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("out-of-scope")]
    public async Task What_ship_says_is_gone_counts_at_once_and_survives_a_restart(string reason)
    {
        Ship.Person("alex");
        var robin = Ship.Person("robin");
        await StartAsync();
        Ship.Reasons[robin] = reason;
        Remove(robin);

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal(reason, (await _test.WithDbAsync(db => db.ShipPeople.AsNoTracking().SingleAsync(p => p.Id == robin, Ct))).RemovedReason);
        // A full answer without them doesn't turn that into "missing".
        Ship.ForgetCursors();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.True((await CopyAsync()).People[robin].Removed);
    }

    [Fact]
    public async Task A_missing_group_keeps_its_members_and_place_and_freezes_the_level()
    {
        var alex = Ship.Person("alex");
        var staff = Ship.Group("Staff", [Ship.Person("root")]);
        await StartAsync((GroupLevels.Admin, staff));
        // Put inside after the level was saved, so only the copy ever saw it there.
        var night = Ship.Group("Night", [alex]);
        Ship.Items.Single(i => (string)i["id"]! == staff.ToString())["memberGroups"] = new[] { night };
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Ship.Drop(night);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.DoesNotContain(night, (await CopyAsync()).Groups.Keys);
        Assert.Equal([alex], await MembersAsync(night));
        Assert.Contains(night, await MembersAsync(staff));
        var link = Assert.Single((await SettingsAsync()).Links);
        Assert.Equal(("Night", night), (Assert.Single(link.Nested).Name, link.Nested[0].Id));
        Assert.True(ShipPlanner.Resolve(await CopyAsync(), link).State.Frozen);
    }

    [Fact]
    public async Task A_group_taken_out_that_ship_still_lists_leaves_the_level()
    {
        var night = Ship.Group("Night", [Ship.Person("alex")]);
        var staff = Ship.Group("Staff", [Ship.Person("root")], [night]);
        await StartAsync((GroupLevels.Admin, staff));
        Assert.Single(Assert.Single((await SettingsAsync()).Links).Nested);

        Ship.Items.Single(i => (string)i["id"]! == staff.ToString())["memberGroups"] = Array.Empty<Guid>();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        var link = Assert.Single((await SettingsAsync()).Links);
        Assert.Empty(link.Nested);
        Assert.False(ShipPlanner.Resolve(await CopyAsync(), link).State.Frozen);
        Assert.DoesNotContain(night, await MembersAsync(staff));
    }

    [Fact]
    public async Task A_missing_group_no_level_needs_is_forgotten()
    {
        var other = Ship.Group("Other", [Ship.Person("alex")]);
        await StartAsync();

        Ship.Drop(other);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.False(await _test.WithDbAsync(db => db.ShipGroups.AnyAsync(g => g.Id == other, Ct)));
        Assert.Empty(await MembersAsync(other));
    }

    [Fact]
    public async Task A_ship_put_back_to_an_older_version_changes_nothing()
    {
        Ship.Person("alex");
        var robin = Ship.Person("robin");
        await StartAsync();
        Remove(robin);
        Ship.ForgetCursors();
        Ship.Totals = false;

        for (var i = 0; i < 3; i++)
        {
            _test.Time.Offset += TimeSpan.FromMinutes(5);
            Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        }

        Assert.Equal(ShipFeedFailure.TooOld, Sync.Status.Failure);
        Assert.True((await CopyAsync()).People[robin].Enabled);
        Assert.Null((await _test.WithDbAsync(db => db.ShipPeople.AsNoTracking().SingleAsync(p => p.Id == robin, Ct))).MissingSince);
    }

    [Fact]
    public async Task While_ship_cant_be_read_the_copy_stays_and_one_entry_says_so_after_a_while()
    {
        Ship.Person("alex");
        await StartAsync();
        Ship.Instead = _ => FakeShipFeed.Json(new { error = "group_unresolved" }, HttpStatusCode.ServiceUnavailable);

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.False(Sync.IsDue);
        Assert.Equal(ShipFeedFailure.GroupUnresolved, Sync.Status.Failure);
        Assert.Equal(0, await EntriesAsync(ShipSync.FailedAction));
        for (var i = 0; i < 3; i++)
        {
            _test.Time.Offset += TimeSpan.FromMinutes(15);
            Assert.True(Sync.IsDue);
            Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        }

        Assert.Equal(1, await EntriesAsync(ShipSync.FailedAction));
        Assert.Single((await CopyAsync()).People);
        Ship.Instead = null;
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, await EntriesAsync(ShipSync.WorksAction));
        Assert.Null(Sync.Status.Problem);
        Assert.NotNull(Sync.Status.LastGood);
    }

    [Fact]
    public async Task Changes_that_dont_fit_the_copy_mean_a_full_answer()
    {
        var alex = Ship.Person("alex");
        await StartAsync();
        var hidden = Guid.NewGuid();
        Ship.Instead = request => request.RequestUri!.AbsolutePath != "/api/directory/v1/changes" ? null
            : FakeShipFeed.Json(new
            {
                items = new object[] { new { type = "group", id = Guid.NewGuid(), name = "Family", members = new[] { alex, hidden }, memberGroups = Array.Empty<Guid>() } },
                cursor = "c9",
                more = false,
            });
        Ship.Requests.Clear();

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Contains(Ship.Requests, r => r.AbsolutePath == "/api/directory/v1/snapshot");
        Assert.Empty((await CopyAsync()).Groups);
    }

    [Fact]
    public async Task Changes_come_in_parts_and_the_last_word_counts()
    {
        var alex = Ship.Person("alex");
        await StartAsync();
        var call = 0;
        object Alex(string name) => new { type = "user", id = alex, username = name, enabled = true };
        Ship.Instead = request => request.RequestUri!.AbsolutePath != "/api/directory/v1/changes" ? null
            : ++call == 1 ? FakeShipFeed.Json(new { items = new[] { Alex("one") }, cursor = "c8", more = true })
            : FakeShipFeed.Json(new { items = new[] { Alex("two") }, cursor = "c9", more = false });

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal("two", (await CopyAsync()).People[alex].Username);
        Assert.Contains("cursor=c8", Ship.Requests[^1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Once_a_day_everybody_is_read()
    {
        Ship.Person("alex");
        await StartAsync();
        _test.Time.Offset += ShipSync.SnapshotEvery;
        Ship.Requests.Clear();

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.DoesNotContain(Ship.Requests, r => r.AbsolutePath == "/api/directory/v1/changes");
    }

    private async Task StartAsync(params (int Level, Guid Group)[] links)
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        await _test.WithDbAsync(async db =>
        {
            await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings
            {
                On = true,
                Issuer = FakeIdp.Issuer,
                Links = [.. links.Select(l => new ShipLevelLink { GroupId = l.Level, ShipGroupId = l.Group })],
            }, Ct);
            return true;
        });
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
    }

    private void Remove(Guid person)
    {
        Ship.Items.RemoveAll(i => (string)i["id"]! == person.ToString());
        foreach (var group in Ship.Items.Where(i => i.ContainsKey("members")))
        {
            group["members"] = ((Guid[])group["members"]!).Where(m => m != person).ToArray();
        }
    }

    private Task<ShipSnapshot> CopyAsync() => _test.WithDbAsync(db => ShipCopy.ReadAsync(db, Ct));

    private Task<ShipDirectorySettings> SettingsAsync() =>
        _test.WithDbAsync(db => new SettingsStore(db, _test.Time).GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct));

    private Task<List<Guid>> MembersAsync(Guid group) =>
        _test.WithDbAsync(db => db.ShipGroupMembers.AsNoTracking().Where(m => m.GroupId == group).Select(m => m.MemberId).ToListAsync(Ct));

    private Task<int> EntriesAsync(string action) => _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == action, Ct));
}
