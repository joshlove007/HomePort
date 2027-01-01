using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Reading SHIP's directory feed, saving the level links, and the admin page. Nothing here may change an account.</summary>
public sealed class ShipDirectoryTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task A_snapshot_is_read_page_by_page_with_homeports_own_client()
    {
        var alex = _test.Ship.Person("alex");
        _test.Ship.Person("robin", enabled: false);
        _test.Ship.Group("Family", [alex]);

        var snapshot = await ReadAsync();

        Assert.Equal(2, snapshot.People.Count);
        Assert.Equal([alex], Assert.Single(snapshot.Groups.Values).Members);
        Assert.Equal(3, _test.Ship.Requests.Count);
        var form = _test.Ship.TokenForm;
        Assert.Equal(("client_credentials", ShipFeed.Scope, FakeIdp.ClientId, FakeIdp.ClientSecret), (form["grant_type"], form["scope"], form["client_id"], form["client_secret"]));
        Assert.Equal(4, form.Count);
        Assert.All(_test.Ship.Requests, url => Assert.DoesNotContain(FakeIdp.ClientSecret, url.ToString(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/oidc/token", 401, "invalid_client", nameof(ShipFeedFailure.ClientRefused))]
    [InlineData("/oidc/token", 400, "unauthorized_client", nameof(ShipFeedFailure.NotShared))]
    [InlineData("/oidc/token", 400, "invalid_scope", nameof(ShipFeedFailure.NotShared))]
    [InlineData("/oidc/token", 404, null, nameof(ShipFeedFailure.NotShared))]
    [InlineData("/oidc/token", 302, null, nameof(ShipFeedFailure.NotShared))]
    [InlineData("/oidc/token", 429, "temporarily_unavailable", nameof(ShipFeedFailure.Busy))]
    [InlineData("/api/directory/v1/snapshot", 403, "forbidden", nameof(ShipFeedFailure.NotShared))]
    [InlineData("/api/directory/v1/snapshot", 404, null, nameof(ShipFeedFailure.NotShared))]
    [InlineData("/api/directory/v1/snapshot", 410, "resync_required", nameof(ShipFeedFailure.Resync))]
    [InlineData("/api/directory/v1/snapshot", 429, "rate_limited", nameof(ShipFeedFailure.Busy))]
    [InlineData("/api/directory/v1/snapshot", 503, "temporarily_unavailable", nameof(ShipFeedFailure.Unreachable))]
    [InlineData("/api/directory/v1/snapshot", 503, "group_unresolved", nameof(ShipFeedFailure.GroupUnresolved))]
    public async Task Every_refusal_says_what_to_fix(string path, int status, string? error, string failure)
    {
        _test.Ship.Person("alex");
        _test.Ship.Instead = request => request.RequestUri!.AbsolutePath != path ? null
            : FakeShipFeed.Json(error is null ? new { } : new { error, error_description = "do not show this" }, (HttpStatusCode)status);

        var exception = await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync());

        Assert.Equal(failure, exception.Failure.ToString());
        Assert.DoesNotContain("do not show", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_under_way_starts_the_snapshot_again_once()
    {
        _test.Ship.Person("alex");
        var first = true;
        _test.Ship.Instead = request =>
        {
            if (!first || request.RequestUri!.AbsolutePath == "/oidc/token")
            {
                return null;
            }

            first = false;
            return FakeShipFeed.Json(new { error = "resync_required" }, HttpStatusCode.Gone);
        };

        Assert.Single((await ReadAsync()).People);
    }

    [Fact]
    public async Task A_change_between_two_pages_means_reading_again()
    {
        var alex = _test.Ship.Person("alex");
        var robin = _test.Ship.Person("robin");
        var family = _test.Ship.Group("Family", [alex, robin]);
        var pages = 0;
        _test.Ship.BeforePage = () =>
        {
            // Sam takes Robin's place on the page that was already read. The counts still match, the members don't.
            if (++pages == 2)
            {
                var sam = Guid.NewGuid();
                _test.Ship.Items[1] = new(_test.Ship.Items[1]) { ["id"] = sam.ToString(), ["username"] = "sam" };
                _test.Ship.Items.Single(i => (string)i["id"]! == family.ToString())["members"] = new[] { alex, sam };
            }
        };

        var snapshot = await ReadAsync();

        Assert.Equal(4, pages);
        Assert.Equal(["alex", "sam"], snapshot.People.Values.Select(p => p.Username).Order());
    }

    [Fact]
    public async Task An_answer_shaped_like_a_real_domains_is_read_whole()
    {
        // As a real SHIP answered: Domain Users holds everybody, a disabled person is listed, and helper groups have no name.
        var people = Enumerable.Range(1, 8).Select(i => _test.Ship.Person($"person{i}")).Append(_test.Ship.Person("off", enabled: false)).ToArray();
        var everybody = _test.Ship.Group("Domain Users", people);
        _test.Ship.Group("Family", people[..3]);
        var helpers = new[] { _test.Ship.Group(null, [people[0]]), _test.Ship.Group(null, [people[1]]) };
        var admins = _test.Ship.Group("Administrators", [], helpers);

        var snapshot = await ReadAsync();
        var plan = ShipPlanner.Plan(snapshot, [new() { GroupId = GroupLevels.Admin, ShipGroupId = admins }, new() { GroupId = GroupLevels.User, ShipGroupId = everybody }], []);

        Assert.Equal((9, 5, 2), (snapshot.People.Count, snapshot.Groups.Count, snapshot.Groups.Values.Count(g => g.Hidden)));
        Assert.Equal([2, 8], plan.Levels.Select(l => l.People));
        Assert.Equal([false, true], plan.Levels.Select(l => l.CoversEveryone));
        Assert.Equal(["person1", "person2"], plan.Rows.Where(r => r.After == GroupLevels.Admin).Select(r => r.Name));
        Assert.DoesNotContain(plan.Rows, r => r.Name == "off");
    }

    [Theory]
    [InlineData("filter_changed")]
    [InlineData("cursor_expired")]
    public async Task Starting_over_works_whatever_reason_ship_gives_and_also_halfway(string reason)
    {
        _test.Ship.Person("alex");
        _test.Ship.Person("robin");
        _test.Ship.Person("sam");
        var refused = false;
        _test.Ship.Instead = request =>
        {
            // The token of the second page isn't good any more.
            if (refused || !request.RequestUri!.Query.Contains("page=", StringComparison.Ordinal))
            {
                return null;
            }

            refused = true;
            return FakeShipFeed.Json(new { error = "resync_required", reason }, HttpStatusCode.Gone);
        };

        Assert.Equal(3, (await ReadAsync()).People.Count);
        Assert.True(refused);
    }

    [Fact]
    public async Task An_older_ship_without_totals_is_fine_but_totals_that_never_match_are_not()
    {
        _test.Ship.Person("alex");
        Assert.True((await ReadAsync()).HasTotals);
        _test.Ship.Totals = false;
        var older = await ReadAsync();
        Assert.Single(older.People);
        Assert.False(older.HasTotals);

        var reads = 0;
        _test.Ship.Instead = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/oidc/token")
            {
                return null;
            }

            reads++;
            return FakeShipFeed.Json(new { items = _test.Ship.Items, next = (string?)null, cursor = "c", totals = new { people = 2, groups = 0 } });
        };

        Assert.Equal(ShipFeedFailure.Resync, (await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync())).Failure);
        Assert.Equal(3, reads);
    }

    [Theory]
    [InlineData("""{"items":[],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a","enabled":true}],"next":"p1","cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a"}],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"not-an-id","username":"a","enabled":true}],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"\ud800","enabled":true}],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"robot","id":"11111111-1111-1111-1111-111111111111"}],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a","enabled":true},{"type":"group","id":"22222222-2222-2222-2222-222222222222","name":"g","members":["33333333-3333-3333-3333-333333333333"],"memberGroups":[]}],"next":null,"cursor":"c"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a","enabled":true}],"next":null}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a","enabled":true}],"next":null,"cursor":"\ud800"}""")]
    [InlineData("""{"items":[{"type":"user","id":"11111111-1111-1111-1111-111111111111","username":"a","enabled":true}],"next":"\ud800","cursor":"c"}""")]
    [InlineData("""{"error":"\ud800"}""")]
    [InlineData("<html>Down for maintenance</html>")]
    public async Task An_answer_that_breaks_the_contract_is_thrown_away_whole(string page)
    {
        _test.Ship.Instead = request => request.RequestUri!.AbsolutePath == "/oidc/token" ? null
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page) };

        var exception = await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync());

        Assert.Equal(ShipFeedFailure.BadAnswer, exception.Failure);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("access_token")]
    public async Task A_token_answer_that_cant_be_read_is_a_problem_too(string field)
    {
        _test.Ship.Instead = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"{{field}}":"\ud800"}""") };

        Assert.Equal(ShipFeedFailure.BadAnswer, (await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync())).Failure);
    }

    [Fact]
    public async Task Pages_from_different_moments_and_pages_that_are_too_large_are_refused()
    {
        var call = 0;
        _test.Ship.Instead = request => request.RequestUri!.AbsolutePath == "/oidc/token" ? null
            : FakeShipFeed.Json(new { items = Array.Empty<object>(), next = $"p{++call}", cursor = $"c{call}" });
        Assert.Equal(ShipFeedFailure.BadAnswer, (await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync())).Failure);

        _test.Ship.Instead = request => request.RequestUri!.AbsolutePath == "/oidc/token" ? null
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string(' ', ShipFeed.MaxPageBytes + 1)) };
        Assert.Equal(ShipFeedFailure.BadAnswer, (await Assert.ThrowsAsync<ShipFeedException>(() => ReadAsync())).Failure);
    }

    [Fact]
    public async Task The_secret_never_goes_to_a_plain_http_address()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var feed = scope.ServiceProvider.GetRequiredService<ShipFeed>();

        await Assert.ThrowsAsync<ShipFeedException>(() => feed.ReadSnapshotAsync(new ShipFeedTarget("http://ship.example.com", "homeport", "synthetic"), Ct));

        Assert.Empty(_test.Ship.Requests);
        Assert.DoesNotContain("synthetic", new ShipFeedTarget("https://ship.example.com", "homeport", "synthetic").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reading_previewing_and_saving_levels_change_no_account()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        await _test.AddUserAsync("stranger", GroupLevels.User);
        var admins = _test.Ship.Group("Admins", [_test.Ship.Person("root"), _test.Ship.Person("new")]);
        var caller = await CallerAsync(root);
        var before = await AccountsAsync();

        var (snapshot, issuer, problem, _) = await ShipDirectoryAdmin.ReadShipAsync(_test.Scopes, caller, Ct);
        Assert.Null(problem);
        var local = await LocalAsync(issuer!);
        var plan = ShipPlanner.Plan(snapshot!, ShipDirectoryAdmin.Draft(new(), [new(GroupLevels.Admin, admins)], snapshot!), local.Accounts);
        Assert.Null(await SaveAsync(caller, snapshot!, new ShipLinkChoice(GroupLevels.Admin, admins)));

        Assert.Equal(ShipOutcome.LosesAccess, Assert.Single(plan.Rows, r => r.Name == "stranger").Outcome);
        Assert.Single(plan.Of(ShipOutcome.NewAccount));
        Assert.Equal(before, await AccountsAsync());
        Assert.Equal(FakeIdp.Issuer, (await SavedAsync()).Issuer);
    }

    [Fact]
    public async Task A_ship_sign_in_or_a_directory_id_ties_an_account_to_its_person()
    {
        var linked = await _test.AddUserAsync("linked", GroupLevels.User);
        var id = Guid.NewGuid();
        await _test.AddUserAsync("directory", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await _test.WithDbAsync(db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "ship", Issuer = FakeIdp.Issuer, Subject = id.ToString(), UserId = linked.Id, Linked = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = "generic", Issuer = "https://other.example.com", Subject = Guid.NewGuid().ToString(), UserId = linked.Id, Linked = DateTime.UtcNow });
            return db.SaveChangesAsync(Ct);
        });

        var local = await LocalAsync(FakeIdp.Issuer);

        Assert.Equal([id], local.Accounts.Single(a => a.Username == "linked").ShipIds);
        Assert.Equal(id, local.Accounts.Single(a => a.Username == "directory").DirectoryId);
        Assert.Empty(local.Accounts.Single(a => a.Username == "linked").OldShipIds);

        // The same link once SHIP has another address. Another provider's ids never count.
        var moved = (await LocalAsync("https://new-ship.example.com")).Accounts.Single(a => a.Username == "linked");
        Assert.Empty(moved.ShipIds);
        Assert.Equal([id], moved.OldShipIds);
    }

    [Fact]
    public async Task A_missing_nested_group_stays_remembered_until_an_admin_accepts_it()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var inner = _test.Ship.Group("Night shift", [_test.Ship.Person("alex")]);
        var admins = _test.Ship.Group("Admins", [_test.Ship.Person("root")], [inner]);
        var family = _test.Ship.Group("Family", []);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new ShipLinkChoice(GroupLevels.Admin, admins)));

        // Saving another level doesn't quietly accept it.
        _test.Ship.Drop(inner);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new ShipLinkChoice(GroupLevels.Admin, admins), new ShipLinkChoice(GroupLevels.User, family)));
        Assert.Equal("Night shift", Assert.Single((await SavedAsync()).Links[0].Nested).Name);

        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new ShipLinkChoice(GroupLevels.Admin, admins, [inner])));
        Assert.Empty(Assert.Single((await SavedAsync()).Links).Nested);
    }

    [Fact]
    public async Task Accepting_a_missing_group_never_covers_one_that_goes_missing_later()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var first = _test.Ship.Group("Night A", [_test.Ship.Person("alex")]);
        var second = _test.Ship.Group("Night B", [_test.Ship.Person("robin")]);
        var admins = _test.Ship.Group("Admins", [_test.Ship.Person("root")], [first, second]);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new ShipLinkChoice(GroupLevels.Admin, admins)));
        var ticked = new ShipLinkChoice(GroupLevels.Admin, admins, [first]);

        _test.Ship.Drop(first);
        _test.Ship.Drop(second);
        var snapshot = _test.Ship.Snapshot();
        var saved = await SavedAsync();

        // The preview still holds the level for the group nobody ticked, and saving is refused.
        Assert.Equal(second, Assert.Single(Assert.Single(ShipDirectoryAdmin.Draft(saved, [ticked], snapshot)).Nested).Id);
        Assert.False(ShipDirectoryAdmin.StillAccepted([first], ShipDirectoryAdmin.CanAccept(saved, admins, snapshot)));
        Assert.Equal(409, (await SaveAsync(caller, snapshot, ticked))!.Status);
        Assert.Equal(2, Assert.Single((await SavedAsync()).Links).Nested.Count);

        Assert.Null(await SaveAsync(caller, snapshot, ticked with { Accepted = [second, first] }));
        Assert.Empty(Assert.Single((await SavedAsync()).Links).Nested);
        // Once nothing is missing there's nothing to accept.
        Assert.Equal(409, (await SaveAsync(caller, snapshot, ticked))!.Status);
    }

    [Fact]
    public async Task Moving_a_group_to_another_level_keeps_its_missing_groups_until_they_are_accepted()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var night = _test.Ship.Group("Night", [_test.Ship.Person("alex")]);
        var staff = _test.Ship.Group("Staff", [_test.Ship.Person("root")], [night]);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new ShipLinkChoice(GroupLevels.CoAdmin, staff)));
        _test.Ship.Drop(night);
        var snapshot = _test.Ship.Snapshot();

        Assert.Equal(night, Assert.Single(ShipDirectoryAdmin.CanAccept(await SavedAsync(), staff, snapshot)).Id);
        Assert.Null(await SaveAsync(caller, snapshot, new ShipLinkChoice(GroupLevels.Admin, staff)));
        Assert.Equal(night, Assert.Single(Assert.Single((await SavedAsync()).Links).Nested).Id);

        // Moved again, and accepted this time: the log says so.
        Assert.Null(await SaveAsync(caller, snapshot, new ShipLinkChoice(GroupLevels.CoAdmin, staff, [night])));
        Assert.Empty(Assert.Single((await SavedAsync()).Links).Nested);
        var last = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == ShipDirectoryAdmin.LinksAction).OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Ct));
        Assert.Contains($"\"Night\" ({night}) accepted as taken out", last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_audit_log_names_each_level_with_its_group_before_and_after()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var inner = _test.Ship.Group("Night", []);
        var admins = _test.Ship.Group("Admins", [_test.Ship.Person("root")], [inner]);
        var family = _test.Ship.Group("Family \"x\"\n" + new string('y', 100), []);
        var friends = _test.Ship.Group("Friends", []);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new(GroupLevels.Admin, admins), new(GroupLevels.User, family)));
        _test.Ship.Drop(inner);
        Assert.Null(await SaveAsync(caller, _test.Ship.Snapshot(), new(GroupLevels.Admin, admins, [inner]), new(GroupLevels.User, friends)));

        var details = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == ShipDirectoryAdmin.LinksAction).OrderBy(a => a.Id).Select(a => a.Detail!).ToListAsync(Ct));

        Assert.Equal(2, details.Count);
        Assert.Contains($"no group → \"Admins\" ({admins})", details[0], StringComparison.Ordinal);
        Assert.Contains($"\"Night\" ({inner}) accepted as taken out", details[1], StringComparison.Ordinal);
        Assert.Contains($"still \"Admins\" ({admins})", details[1], StringComparison.Ordinal);
        Assert.Contains($"\"Family 'x' {new string('y', 53)}…\" ({family}) → \"Friends\" ({friends})", details[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Many_levels_go_over_more_than_one_audit_entry_and_none_is_cut_off()
    {
        var after = new ShipDirectorySettings { Links = [.. Enumerable.Range(1, 40).Select(i => new ShipLevelLink { GroupId = i, ShipGroupId = Guid.NewGuid(), Name = new string('n', 100) })] };

        var entries = ShipDirectoryAdmin.AuditDetails(new(), after, [], []);

        Assert.All(entries, entry => Assert.InRange(entry.Length, 1, 2000));
        Assert.All(after.Links, link => Assert.Contains(entries, entry => entry.Contains(link.ShipGroupId.ToString(), StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Only_admins_save_levels_and_only_real_groups_once()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var coAdmin = await CallerAsync(await _test.AddUserAsync("helper", GroupLevels.CoAdmin));
        var admins = _test.Ship.Group("Admins", [_test.Ship.Person("root")]);
        var snapshot = _test.Ship.Snapshot();

        Assert.Equal(403, (await SaveAsync(coAdmin, snapshot, new ShipLinkChoice(GroupLevels.Admin, admins)))!.Status);
        Assert.NotNull((await ShipDirectoryAdmin.ReadShipAsync(_test.Scopes, coAdmin, Ct)).Problem);
        Assert.Empty(_test.Ship.Requests);
        Assert.Equal(422, (await SaveAsync(admin, snapshot, new ShipLinkChoice(GroupLevels.Admin, Guid.NewGuid())))!.Status);
        Assert.Equal(422, (await SaveAsync(admin, snapshot, new ShipLinkChoice(GroupLevels.AnySignedIn, admins)))!.Status);
        Assert.Equal(422, (await SaveAsync(admin, snapshot, new ShipLinkChoice(GroupLevels.Admin, admins), new ShipLinkChoice(GroupLevels.User, admins)))!.Status);
        Assert.Empty((await SavedAsync()).Links);
    }

    [Fact]
    public async Task Without_ship_sign_in_the_preview_says_to_set_it_up()
    {
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        var (snapshot, _, problem, failure) = await ShipDirectoryAdmin.ReadShipAsync(_test.Scopes, caller, Ct);

        Assert.Null(snapshot);
        Assert.Null(failure);
        Assert.Contains("Set up SHIP sign-in first", problem, StringComparison.Ordinal);
    }

    /// <summary>The page calls that the next step, not a problem.</summary>
    [Fact]
    public async Task Reading_tells_when_ship_doesnt_share_its_people_yet()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        var caller = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        _test.Ship.Instead = request => request.RequestUri!.AbsolutePath == "/oidc/token" ? null : FakeShipFeed.Json(new { error = "forbidden" }, HttpStatusCode.Forbidden);

        var (snapshot, _, problem, failure) = await ShipDirectoryAdmin.ReadShipAsync(_test.Scopes, caller, Ct);

        Assert.Null(snapshot);
        Assert.Equal(ShipFeedFailure.NotShared, failure);
        Assert.Contains("Directory feed", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_is_for_admins_and_linked_from_the_ship_card()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        using var admin = await _test.SignedInClientAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        using var coAdmin = await _test.SignedInClientAsync(await _test.AddUserAsync("helper", GroupLevels.CoAdmin));
        var path = new Uri(ShipDirectoryPage.Path, UriKind.Relative);

        Assert.Contains("Nothing changes before you turn it on", WebUtility.HtmlDecode(await admin.GetStringAsync(path, Ct)), StringComparison.Ordinal);
        Assert.Contains($"href=\"{ShipDirectoryPage.Path}\"", await admin.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct), StringComparison.Ordinal);
        using var refused = await coAdmin.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        // Opening the page reads nothing from SHIP.
        Assert.Empty(_test.Ship.Requests);
    }

    private async Task<ShipSnapshot> ReadAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ShipFeed>().ReadSnapshotAsync(new ShipFeedTarget(FakeIdp.Issuer, FakeIdp.ClientId, FakeIdp.ClientSecret), Ct);
    }

    private Task<ShipLocalState> LocalAsync(string issuer) =>
        _test.WithDbAsync(db => ShipDirectoryAdmin.LocalStateAsync(db, new SettingsStore(db, _test.Time), issuer, DateTime.UtcNow, Ct));

    private Task<ShipDirectorySettings> SavedAsync() =>
        _test.WithDbAsync(db => new SettingsStore(db, _test.Time).GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, Ct));

    private Task<string> AccountsAsync() =>
        _test.WithDbAsync(async db => JsonSerializer.Serialize(await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(Ct)));

    private Task<AdminError?> SaveAsync(CurrentUser caller, ShipSnapshot snapshot, params ShipLinkChoice[] choices) =>
        AdminPage.RunAsCallerAsync(_test.Scopes, caller, _test.Time,
            (services, current) => ShipDirectoryAdmin.SaveAsync(services, current, _test.Time, snapshot, FakeIdp.Issuer, choices, null, Ct));

    private async Task<CurrentUser> CallerAsync(User user)
    {
        await _test.NoSecondFactorAsync();
        var sessionId = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }
}
