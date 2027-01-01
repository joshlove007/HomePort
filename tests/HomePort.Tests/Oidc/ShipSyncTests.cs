using System.Net;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using Microsoft.AspNetCore.WebUtilities;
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

        // SHIP doesn't say that it's gone: it just isn't there.
        Ship.Drop(night);
        Ship.ForgetCursors();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.DoesNotContain(night, (await CopyAsync()).Groups.Keys);
        Assert.Equal([alex], await MembersAsync(night));
        Assert.Contains(night, await MembersAsync(staff));
        var link = Assert.Single((await SettingsAsync()).Links);
        Assert.Equal(("Night", night), (Assert.Single(link.Nested).Name, link.Nested[0].Id));
        Assert.True(ShipPlanner.Resolve(await CopyAsync(), link).State.Frozen);
        // Said once, however often it's read.
        Ship.ForgetCursors();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, await EntriesAsync(ShipSync.FrozenAction));
    }

    [Theory]
    [MemberData(nameof(ShipRuleCases.LaterNames), MemberType = typeof(ShipRuleCases))]
    public async Task Whoever_had_a_level_through_a_missing_group_keeps_it_and_nobody_else(string name)
    {
        var rule = ShipRuleCases.GetLater(name, Ship);
        await StartAsync([.. rule.Links.Select(l => (l.GroupId, l.ShipGroupId))]);

        rule.Then!();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        // Still so when everybody is read again.
        for (var i = 0; i < 2; i++)
        {
            var plan = ShipPlanner.Plan(await CopyAsync(), (await SettingsAsync()).Links, rule.Accounts);
            foreach (var (id, expected) in rule.Expected)
            {
                var row = Assert.Single(plan.Rows, r => r.AccountId == id);
                Assert.Equal((id, expected.Level), (id, row.After));
            }

            Ship.ForgetCursors();
            Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        }
    }

    [Fact]
    public async Task Taken_out_only_counts_once_the_group_around_it_says_so_too()
    {
        var alex = Ship.Person("alex");
        var night = Ship.Group("Night", [alex]);
        var staff = Ship.Group("Staff", [Ship.Person("root")], [night]);
        await StartAsync((GroupLevels.Admin, staff));
        Ship.Instead = request => request.RequestUri!.AbsolutePath != "/api/directory/v1/changes" ? null
            : FakeShipFeed.Json(new { items = new object[] { new { type = "group", id = night, deleted = true, reason = "deleted" } }, cursor = "c9", more = false });

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        var level = ShipPlanner.Resolve(await CopyAsync(), Assert.Single((await SettingsAsync()).Links)).State;
        Assert.Equal((true, true), (level.FrozenFor([alex]), level.HadItThroughMissing?.SetEquals([alex])));
        Assert.Equal(1, await EntriesAsync(ShipSync.FrozenAction));
    }

    [Fact]
    public async Task A_group_ship_names_but_never_lists_freezes_the_level_in_the_copy_too()
    {
        var root = Ship.Person("root");
        var staff = Ship.Group("Staff", [root], [Guid.NewGuid()]);

        await StartAsync((GroupLevels.Admin, staff));

        var level = ShipPlanner.Resolve(await CopyAsync(), Assert.Single((await SettingsAsync()).Links)).State;
        Assert.True(level.Frozen);
        Assert.Null(level.HadItThroughMissing);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("out-of-scope")]
    public async Task Changes_that_take_everybody_out_are_never_believed(string reason)
    {
        Guid[] people = [Ship.Person("alex"), Ship.Person("robin")];
        await StartAsync();
        foreach (var person in people)
        {
            Ship.Reasons[person] = reason;
            Remove(person);
        }

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal(ShipFeedFailure.BadAnswer, Sync.Status.Failure);
        Assert.Contains("no people at all", Sync.Status.Problem, StringComparison.Ordinal);
        Assert.All((await CopyAsync()).People.Values, p => Assert.True(p.Enabled));
        _test.Time.Offset += ShipSync.AlertAfter;
        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, await EntriesAsync(ShipSync.FailedAction));
    }

    [Theory]
    [InlineData("too large")]
    [InlineData("nonsense")]
    public async Task Changes_that_cant_be_read_mean_a_full_answer_at_once(string answer)
    {
        Ship.Person("alex");
        var robin = Ship.Person("robin");
        await StartAsync();
        Ship.Items.Single(i => (string)i["id"]! == robin.ToString())["enabled"] = false;
        Ship.Instead = request => request.RequestUri!.AbsolutePath != "/api/directory/v1/changes" ? null
            : answer == "too large" ? FakeShipFeed.Json(new { items = Array.Empty<object>(), cursor = "c9", more = false, padding = new string('x', ShipFeed.MaxPageBytes) })
            : FakeShipFeed.Json(new { nothing = true });

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.False((await CopyAsync()).People[robin].Enabled);
    }

    [Fact]
    public async Task A_full_answer_with_too_large_pages_is_asked_for_in_smaller_ones()
    {
        Ship.PageSize = 500;
        for (var i = 1; i <= 12; i++)
        {
            Big(Ship.Group($"Group {i}", []), ShipFeed.MaxPageBytes / 4);
        }

        for (var i = 1; i <= 30; i++)
        {
            Ship.Person($"person{i}");
        }

        await StartAsync();

        var copy = await CopyAsync();
        Assert.Equal((30, 12), (copy.People.Count, copy.Groups.Count));
        var sizes = Ship.Requests.Where(r => r.Query.Contains("limit=", StringComparison.Ordinal))
            .Select(r => int.Parse(QueryHelpers.ParseQuery(r.Query)["limit"].ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal([500, 250, 125, 62, 31, 15, 7, 3], sizes.Take(8));
        // Past the big ones it asks for more at a time again.
        Assert.True(sizes[^1] > 3, string.Join(", ", sizes));
    }

    [Fact]
    public async Task A_group_too_large_for_any_page_is_named()
    {
        Ship.Person("alex");
        await StartAsync();
        var id = Ship.Group("Every\u202eone\u0007", []);
        Big(id, ShipFeed.MaxPageBytes);
        Ship.ForgetCursors();

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Contains($"the group \"Everyone\" ({id}) is too large", Sync.Status.Problem, StringComparison.Ordinal);
        Assert.Contains("fewer members", Sync.Status.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("Update SHIP", Sync.Status.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("members")]
    [InlineData("name")]
    [InlineData("stranger")]
    public async Task An_odd_group_is_named(string odd)
    {
        Ship.Person("alex");
        await StartAsync();
        var id = Ship.Group("Family", []);
        var item = Ship.Items.Single(i => (string)i["id"]! == id.ToString());
        _ = odd switch
        {
            "members" => item["members"] = null,
            "name" => item["name"] = "Family" + new string('y', 5000),
            _ => item["members"] = new[] { Guid.NewGuid() },
        };
        Ship.ForgetCursors();

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Contains("the group \"Family", Sync.Status.Problem, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), Sync.Status.Problem, StringComparison.Ordinal);
        Assert.InRange(Sync.Status.Problem!.Length, 1, 600);
    }

    private void Big(Guid id, int size) => Ship.Items.Single(i => (string)i["id"]! == id.ToString())["padding"] = new string('x', size);

    [Fact]
    public async Task Everybody_waiting_shares_one_read_and_one_failure()
    {
        Ship.Person("alex");
        await StartAsync();
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        using var asked = new SemaphoreSlim(0);
        using var answer = new ManualResetEventSlim();
        Ship.Instead = _ =>
        {
            asked.Release();
            answer.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            return FakeShipFeed.Json(new { error = "temporarily_unavailable" }, HttpStatusCode.ServiceUnavailable);
        };
        Ship.Requests.Clear();

        var first = Sync.ReadAsync(TimeSpan.FromSeconds(5), Ct);
        await asked.WaitAsync(Ct);
        using var left = new CancellationTokenSource();
        var gone = Sync.ReadAsync(TimeSpan.FromSeconds(5), left.Token);
        List<Task<bool>> others = [.. Enumerable.Range(0, 5).Select(i => Sync.ReadAsync(i == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(5), Ct))];
        await Task.Delay(200, Ct);
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        answer.Set();

        Assert.False(await first);
        Assert.All(await Task.WhenAll(others), Assert.False);
        Assert.Single(Ship.Requests);
        // Signing in doesn't ask again before it's due, and the next regular read is a minute away, not ten.
        Assert.False(await Sync.ReadAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Single(Ship.Requests);
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.True(Sync.IsDue);
    }

    [Fact]
    public async Task Nobody_asks_again_before_ship_allows_it()
    {
        Ship.Person("alex");
        await StartAsync();
        Ship.Instead = _ =>
        {
            var busy = FakeShipFeed.Json(new { error = "slow_down" }, HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new(TimeSpan.FromMinutes(3));
            return busy;
        };
        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Ship.Instead = null;
        Ship.Requests.Clear();

        _test.Time.Offset += TimeSpan.FromMinutes(2);
        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Empty(Ship.Requests);
        Assert.False(Sync.IsDue);

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
    }

    [Fact]
    public async Task Turned_off_and_on_again_during_a_read_loses_no_change()
    {
        Ship.Person("alex");
        var robin = Ship.Person("robin");
        await StartAsync();
        Ship.Items.Single(i => (string)i["id"]! == robin.ToString())["enabled"] = false;
        Ship.Instead = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/directory/v1/changes")
            {
                SwitchAsync(false).GetAwaiter().GetResult();
            }

            return null;
        };

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Ship.Instead = null;
        await SwitchAsync(true);
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.False((await CopyAsync()).People[robin].Enabled);
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("changes, right before they're saved")]
    [InlineData("nothing new")]
    [InlineData("the first page of everybody")]
    [InlineData("the last page of everybody")]
    [InlineData("trouble")]
    public async Task What_was_read_only_counts_for_the_address_it_was_read_from(string read)
    {
        var alex = Ship.Person("alex");
        var robin = Ship.Person("robin");
        var staff = Ship.Group("Staff", [alex, robin]);
        await StartAsync((GroupLevels.User, staff));
        var before = await SavedAsync();
        Assert.Contains("robin 4 False", before, StringComparison.Ordinal);

        // The same directory behind another SHIP, which has one more person. The old one says by now that Robin is gone.
        var other = new FakeShipFeed();
        other.Person("alex", id: alex);
        other.Person("robin", id: robin);
        var kim = other.Person("kim");
        other.Group("Staff", [alex, robin, kim], id: staff);
        if (read is not "nothing new")
        {
            Remove(robin);
        }

        if (read.EndsWith("everybody", StringComparison.Ordinal))
        {
            Ship.PageSize = 1;
            Ship.ForgetCursors();
        }

        using var elsewhere = new HttpMessageInvoker(other);
        using var asked = new SemaphoreSlim(0);
        using var answer = new ManualResetEventSlim();
        var held = false;
        void Hold()
        {
            held = true;
            asked.Release();
            Assert.True(answer.Wait(TimeSpan.FromSeconds(30), CancellationToken.None));
        }

        var hosts = new List<string>();
        Ship.Instead = request =>
        {
            var url = request.RequestUri!;
            hosts.Add(url.Host);
            if (url.Host == "new.example.com")
            {
                return elsewhere.SendAsync(request, CancellationToken.None).GetAwaiter().GetResult();
            }

            if (!held && read switch
            {
                "changes" or "nothing new" => url.AbsolutePath.EndsWith("/changes", StringComparison.Ordinal),
                "the first page of everybody" => url.AbsolutePath.EndsWith("/snapshot", StringComparison.Ordinal),
                "the last page of everybody" => url.Query.Contains("page=", StringComparison.Ordinal),
                "trouble" => true,
                _ => false,
            })
            {
                Hold();
            }

            return read == "trouble" ? FakeShipFeed.Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized) : null;
        };
        if (read.StartsWith("changes, ", StringComparison.Ordinal))
        {
            _test.Writes.Before = () =>
            {
                _test.Writes.Before = null;
                Hold();
                return Task.CompletedTask;
            };
        }

        var reading = Sync.ReadAsync(TimeSpan.Zero, Ct);
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await PointElsewhereAsync();
        answer.Set();

        Assert.False(await reading);
        Assert.All(hosts, host => Assert.Equal("idp.test", host));
        Assert.Equal(before, await SavedAsync());
        Assert.Null(Sync.Status.Problem);
        // The next look reads, not the next regular minute, and everybody: the old cursor means nothing there.
        Assert.True(Sync.IsDue);
        hosts.Clear();
        other.Requests.Clear();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.All(hosts, host => Assert.Equal("new.example.com", host));
        Assert.DoesNotContain(other.Requests, r => r.AbsolutePath.EndsWith("/changes", StringComparison.Ordinal));
        Assert.Equal(["alex", "kim", "robin"], (await CopyAsync()).People.Values.Where(p => p.Enabled).Select(p => p.Username).Order());
        var after = await SavedAsync();
        Assert.Contains("robin 4 False", after, StringComparison.Ordinal);
        Assert.Contains("kim 4 False", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_client_at_the_same_address_reads_everybody_first()
    {
        Ship.Person("alex");
        await StartAsync();
        await SaveProviderAsync(p => p.ClientId = "homeport-2");
        Ship.Requests.Clear();

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.DoesNotContain(Ship.Requests, r => r.AbsolutePath == "/api/directory/v1/changes");
        Ship.Requests.Clear();
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Contains(Ship.Requests, r => r.AbsolutePath == "/api/directory/v1/changes");
    }

    [Fact]
    public async Task What_cant_be_saved_counts_as_a_failure_and_the_alert_isnt_lost()
    {
        Ship.Person("alex");
        await StartAsync();
        Ship.Person("robin");
        _test.Saves.Before = _ => throw new InvalidOperationException("The disk is full.");

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(ShipFeedFailure.NotStored, Sync.Status.Failure);
        _test.Time.Offset += ShipSync.AlertAfter;
        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        _test.Saves.Before = null;
        Assert.Equal(0, await EntriesAsync(ShipSync.FailedAction));

        Ship.Instead = _ => FakeShipFeed.Json(new { error = "temporarily_unavailable" }, HttpStatusCode.ServiceUnavailable);
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(1, await EntriesAsync(ShipSync.FailedAction));

        Ship.Instead = null;
        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));
        Assert.Equal(2, (await CopyAsync()).People.Count);
    }

    [Fact]
    public async Task The_same_id_as_a_person_and_a_group_is_refused()
    {
        var alex = Ship.Person("alex");
        await StartAsync();
        Ship.Group("Staff", [alex], [alex]);

        Assert.False(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal(ShipFeedFailure.BadAnswer, Sync.Status.Failure);
        Assert.Empty((await CopyAsync()).Groups);
    }

    [Fact]
    public async Task A_clock_that_is_set_back_doesnt_stop_the_reading()
    {
        Ship.Person("alex");
        await StartAsync();
        _test.Time.ClockSet = TimeSpan.FromHours(-3);
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        Assert.True(Sync.IsDue);
        Ship.Requests.Clear();

        Assert.True(await Sync.ReadAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.NotEmpty(Ship.Requests);
    }

    [Fact]
    public async Task One_change_writes_one_row()
    {
        Guid[] people = [.. Enumerable.Range(0, 30).Select(i => Ship.Person($"person{i}"))];
        Ship.Group("Everyone", people);
        Ship.PageSize = 100;
        await StartAsync();
        Ship.Items.Single(i => (string)i["id"]! == people[7].ToString())["enabled"] = false;
        var written = new List<string>();
        _test.Saves.Before = data =>
        {
            written.AddRange(data.Context!.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity.GetType().Name).Where(name => name.StartsWith("Ship", StringComparison.Ordinal)));
            return Task.CompletedTask;
        };

        Assert.True(await Sync.ReadAsync(TimeSpan.Zero, Ct));

        Assert.Equal([nameof(ShipPersonRow)], written);
        Assert.False((await CopyAsync()).People[people[7]].Enabled);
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

    private Task<bool> PointElsewhereAsync() => SaveProviderAsync(p => p.DiscoveryUrl = "https://new.example.com/.well-known/openid-configuration");

    // As an Admin's save does: the settings and the time of the change in one write.
    private Task<bool> SaveProviderAsync(Action<OidcProviderSettings> change) => _test.WithDbAsync(async db =>
    {
        var store = new SettingsStore(db, _test.Time);
        var section = OidcProviderSettings.SectionFor(OidcPresets.Ship);
        var before = await store.GetAsync<OidcProviderSettings>(section, Ct);
        var after = FormSnapshot.Copy(before);
        change(after);
        OidcAdminRights.ForgetTrust(OidcPresets.Find(OidcPresets.Ship)!, before, after, _test.Time.GetUtcNow().UtcDateTime);
        await store.SaveAsync(section, after, Ct);
        return true;
    });

    // The accounts, the copy and what HomePort knows about it.
    private Task<string> SavedAsync() => _test.WithDbAsync(async db => string.Join('\n',
    [
        .. await db.Users.OrderBy(u => u.Id).Select(u => $"{u.Username} {u.GroupId} {u.Disabled}").ToListAsync(Ct),
        .. await db.ShipPeople.OrderBy(p => p.Id).Select(p => $"{p.Username} {p.Enabled} {p.MissingSince} {p.RemovedReason}").ToListAsync(Ct),
        .. await db.ShipGroupMembers.OrderBy(m => m.GroupId).ThenBy(m => m.MemberId).Select(m => $"{m.GroupId} {m.MemberId}").ToListAsync(Ct),
        .. await db.Settings.Where(s => s.Name == ShipDirectoryState.Section).Select(s => s.Json).ToListAsync(Ct),
        .. await db.AuditLog.OrderBy(e => e.Id).Select(e => $"{e.Action} {e.Detail}").ToListAsync(Ct),
    ]));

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

    private async Task SwitchAsync(bool on) => await _test.WithDbAsync(async db =>
    {
        var store = new SettingsStore(db, _test.Time);
        var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct);
        settings.On = on;
        await store.SaveAsync(ShipDirectorySettings.Section, settings, Ct);
        return true;
    });

    private Task<int> EntriesAsync(string action) => _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == action, Ct));
}
