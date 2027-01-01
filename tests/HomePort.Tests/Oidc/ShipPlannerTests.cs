using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Tests.Oidc;

/// <summary>What following SHIP would do to accounts: matching, levels, and never taking access away because a group is missing.</summary>
public sealed class ShipPlannerTests : IDisposable
{
    private readonly FakeShipFeed _ship = new();

    public void Dispose() => _ship.Dispose();

    [Fact]
    public void The_best_level_wins_through_groups_inside_groups_even_in_a_circle()
    {
        var alex = _ship.Person("alex");
        var robin = _ship.Person("robin");
        var inner = Guid.NewGuid();
        var admins = _ship.Group("Admins", [], [inner]);
        _ship.Group(null, [alex], [admins], inner);
        var family = _ship.Group("Family", [alex, robin]);

        var plan = Plan([Link(GroupLevels.User, family), Link(GroupLevels.Admin, admins)]);

        Assert.Equal(GroupLevels.Admin, Row(plan, "alex").After);
        Assert.Equal(GroupLevels.User, Row(plan, "robin").After);
        Assert.All(plan.Rows, row => Assert.Equal(ShipOutcome.NewAccount, row.Outcome));
        Assert.True(plan.HasAdmin);
    }

    [Fact]
    public void Somebody_new_without_an_email_address_is_marked_as_perhaps_not_a_person()
    {
        var family = _ship.Group("Family", [_ship.Person("svc-backup"), _ship.Person("alex", email: "alex@example.com")]);

        var plan = Plan([Link(GroupLevels.User, family)]);

        Assert.True(Row(plan, "svc-backup").MaybeNotAPerson);
        Assert.False(Row(plan, "alex").MaybeNotAPerson);
    }

    [Fact]
    public void The_directory_id_decides_before_the_user_name()
    {
        var alex = _ship.Person("alexandra");
        var newAlex = _ship.Person("alex");
        var family = _ship.Group("Family", [alex, newAlex]);

        // Alex was renamed in SHIP and somebody new got the old name.
        var plan = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User, alex));

        var old = Assert.Single(plan.Rows, r => r.AccountId == 1);
        Assert.Equal((ShipOutcome.NoChange, alex, false), (old.Outcome, old.ShipId!.Value, old.ByName));
        Assert.Contains("\"alexandra\"", old.Detail, StringComparison.Ordinal);
        var refused = Assert.Single(plan.Rows, r => r.ShipId == newAlex);
        Assert.Equal((ShipOutcome.Conflict, (int?)null), (refused.Outcome, refused.AccountId));
    }

    [Fact]
    public void A_new_user_name_that_somebody_else_already_has_is_a_conflict_and_the_old_one_stays()
    {
        var alex = _ship.Person("robin");
        var family = _ship.Group("Family", [alex]);

        var plan = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User, alex), Account(2, "robin", GroupLevels.User));

        var row = Assert.Single(plan.Rows, r => r.ShipId == alex);
        Assert.Equal((ShipOutcome.Conflict, 1, GroupLevels.User), (row.Outcome, row.AccountId!.Value, row.After!.Value));
        Assert.Contains("keep the old one", row.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_admin_matched_by_name_needs_a_tick_and_an_email_only_gives_a_hint()
    {
        var root = _ship.Person("Root");
        var sam = _ship.Person("sam", email: "sam@example.com");
        var admins = _ship.Group("Admins", [root, sam]);

        var plan = Plan([Link(GroupLevels.Admin, admins)],
            Account(1, "root", GroupLevels.Admin), Account(2, "samuel", GroupLevels.Admin) with { Email = "SAM@example.com" });

        Assert.True(Row(plan, "root").NeedsTick);
        var added = Assert.Single(plan.Rows, r => r.ShipId == sam);
        Assert.Equal((ShipOutcome.NewAccount, (int?)null), (added.Outcome, added.AccountId));
        Assert.Contains("\"samuel\"", added.Detail, StringComparison.Ordinal);
        Assert.Equal(ShipOutcome.LosesAccess, Row(plan, "samuel").Outcome);
    }

    [Fact]
    public void Names_nobody_can_vouch_for_are_conflicts()
    {
        var one = _ship.Person("one");
        var two = _ship.Person("two");
        var twins = new[] { _ship.Person("twin"), _ship.Person("TWIN") };
        var three = _ship.Person("three");
        var family = _ship.Group("Family", [one, two, three, .. twins]);

        var plan = Plan([Link(GroupLevels.User, family)],
            Account(1, "one", GroupLevels.User) with { NameTrusted = false },
            Account(2, "other", GroupLevels.User) with { PrincipalName = "two" },
            Account(3, "a", GroupLevels.User, three), Account(4, "b", GroupLevels.User, three));

        Assert.All(plan.Rows.Where(r => r.ShipId is not null), row => Assert.Equal(ShipOutcome.Conflict, row.Outcome));
        // Both accounts of "three" are listed.
        Assert.Equal(6, plan.Of(ShipOutcome.Conflict).Count());
        Assert.All(plan.Rows.Where(r => r is { ShipId: not null, AccountId: not null }), row => Assert.Equal(row.ShipId != three, row.ByName));
        Assert.Equal("other", Assert.Single(plan.Of(ShipOutcome.LosesAccess)).Name);
    }

    [Theory]
    [MemberData(nameof(ShipRuleCases.Names), MemberType = typeof(ShipRuleCases))]
    public void Rules_about_disabled_people_and_ship_ids_hold(string name)
    {
        using var rule = ShipRuleCases.Get(name);

        var plan = ShipPlanner.Plan(rule.Ship.Snapshot(), rule.Links, rule.Accounts);

        foreach (var (id, expected) in rule.Expected)
        {
            var row = Assert.Single(plan.Rows, r => r.AccountId == id);
            // An Admin matched by name needs one too, but those are ticked before it's turned on.
            Assert.Equal(expected, new ShipRuleExpected(row.After, row.ShipId, row.NeedsSorting) { Tick = row.IsOldAccount });
            var account = rule.Accounts.Single(a => a.Id == id);
            Assert.Equal(account.GroupId == GroupLevels.Admin && expected.Level != GroupLevels.Admin, plan.StoppedTokens.Any(t => t.Owner == account.Username));
        }
    }

    [Fact]
    public void A_changed_address_is_said_and_a_different_directory_too()
    {
        var alex = _ship.Person("alex");
        var family = _ship.Group("Family", [alex]);

        var moved = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User) with { OldShipIds = [alex] });
        Assert.Contains("address has changed", Assert.Single(moved.Rows).Detail, StringComparison.Ordinal);
        Assert.Equal(0, moved.UnknownIds);

        var other = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User) with { OldShipIds = [Guid.NewGuid()] }, Account(2, "robin", GroupLevels.User, Guid.NewGuid()));
        Assert.Equal(2, other.UnknownIds);
        Assert.Equal(ShipOutcome.Conflict, Assert.Single(other.Rows, r => r.ShipId == alex).Outcome);
        Assert.Equal(2, other.Of(ShipOutcome.LosesAccess).Count());
    }

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(9, 10, true)]
    [InlineData(8, 10, false)]
    [InlineData(2, 2, false)]
    public void A_group_with_everybody_or_nearly_everybody_is_noticed(int inside, int all, bool expected)
    {
        var people = Enumerable.Range(0, all).Select(i => _ship.Person($"person{i}")).ToArray();
        // Disabled people don't count, on either side.
        var off = _ship.Person("off", enabled: false);
        var group = _ship.Group("Domain Users", [.. people.Take(inside), off]);

        Assert.Equal(expected, Assert.Single(Plan([Link(GroupLevels.Admin, group)]).Levels).CoversEveryone);
    }

    [Fact]
    public void What_matters_comes_first_and_every_row_is_in_one_section()
    {
        var root = _ship.Person("zoe", email: "zoe@example.com");
        var boss = _ship.Person("yara", email: "yara@example.com");
        var many = Enumerable.Range(0, 300).Select(i => _ship.Person($"new{i:000}", email: $"new{i:000}@example.com")).ToArray();
        var admins = _ship.Group("Admins", [root, boss]);
        var family = _ship.Group("Family", [.. many, _ship.Person("untrusted")]);

        var plan = Plan([Link(GroupLevels.Admin, admins), Link(GroupLevels.User, family)],
            Account(1, "zoe", GroupLevels.Admin), Account(2, "gone", GroupLevels.User), Account(3, "untrusted", GroupLevels.User) with { NameTrusted = false });
        var sections = ShipPreview.Sections(plan);

        Assert.Equal(["Would lose access", "New Admins and Co-Admins", "Admins and Co-Admins matched by user name", "Needs sorting out first", "Would get an account"], sections.Select(s => s.Title));
        Assert.Equal([1, 1, 1, 1, 300], sections.Select(s => s.Rows.Count));
        Assert.Equal(plan.Rows.Count, sections.Sum(s => s.Rows.Count));
        Assert.Equal("new299", Assert.Single(ShipPreview.Search(sections[^1].Rows, " NEW299 ")).Name);
    }

    [Fact]
    public void People_nothing_changes_for_come_last_and_folded_after_whoever_stays()
    {
        var root = _ship.Person("zoe", email: "zoe@example.com");
        var admins = _ship.Group("Admins", [root]);
        for (var i = 0; i < 55; i++)
        {
            _ship.Person($"other{i:00}", email: $"other{i:00}@example.com");
        }

        var sections = ShipPreview.Sections(Plan([Link(GroupLevels.Admin, admins)], Account(1, "zoe", GroupLevels.Admin, root)));

        Assert.Equal([("Keeps the same level", 1, false), ("Not in a linked group, so no account", 55, true)], sections.Select(s => (s.Title, s.Rows.Count, s.Quiet)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_turning_it_on_does_is_said_with_names(bool ticked)
    {
        var boss = _ship.Person("boss", email: "boss@example.com");
        var casey = _ship.Person("casey");
        var back = _ship.Person("robin");
        var admins = _ship.Group("Admins", [boss, _ship.Person("yara")]);
        var family = _ship.Group("Family", [casey, back, _ship.Person("morgan")]);

        var plan = Plan([Link(GroupLevels.Admin, admins), Link(GroupLevels.User, family)],
            Account(1, "boss", GroupLevels.Admin, boss), Account(2, "gone", GroupLevels.User), Account(3, "casey", GroupLevels.PowerUser, casey), Account(4, "robin", GroupLevels.User, back) with { Disabled = true, AsksBack = true });
        var changes = ShipPreview.Changes(plan, ticked ? new HashSet<int> { 4 } : []);

        // The new Admin before the others.
        List<string> expected = ["account loses access: gone", "account gets a lower level: casey", "new account is made: yara, morgan"];
        if (ticked)
        {
            expected.Insert(2, "account gets access back: robin");
        }

        Assert.Equal(expected, changes.Select(c => $"{c.One}: {string.Join(", ", c.Rows.Select(r => r.Name))}"));
    }

    [Fact]
    public void A_user_name_that_is_too_long_is_a_conflict_and_never_shortened()
    {
        var known = _ship.Person(new string('a', 101));
        var added = _ship.Person(new string('b', 101));
        var fits = _ship.Person(new string('c', 100));
        var family = _ship.Group("Family", [known, added, fits]);

        var plan = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User, known));

        var kept = Assert.Single(plan.Rows, r => r.ShipId == known);
        Assert.Equal((ShipOutcome.Conflict, GroupLevels.User), (kept.Outcome, kept.After!.Value));
        Assert.Equal(ShipOutcome.Conflict, Assert.Single(plan.Rows, r => r.ShipId == added).Outcome);
        Assert.Equal(ShipOutcome.NewAccount, Assert.Single(plan.Rows, r => r.ShipId == fits).Outcome);
    }

    [Fact]
    public void The_local_account_is_left_alone_and_nobody_gets_its_name()
    {
        var family = _ship.Group("Family", [_ship.Person("rescue")]);

        var plan = Plan([Link(GroupLevels.User, family)], Account(1, "Rescue", GroupLevels.Admin) with { IsLocal = true, HasOwnPassword = true, Tokens = ["Backup script"] });

        var row = Assert.Single(plan.Rows);
        Assert.Equal((ShipOutcome.Conflict, (int?)null), (row.Outcome, row.AccountId));
        Assert.Empty(plan.PasswordUsers);
        Assert.Empty(plan.StoppedTokens);
    }

    [Fact]
    public void Search_finds_an_account_by_its_names_in_ship_too()
    {
        var alex = _ship.Person("alexandra");
        _ship.Items[^1]["displayName"] = "Alexandra Example";
        var family = _ship.Group("Family", [alex]);

        var plan = Plan([Link(GroupLevels.User, family)], Account(1, "alex", GroupLevels.User, alex));

        Assert.All("alex,alexandra,a example".Split(','), text => Assert.Single(ShipPreview.Search(plan.Rows, text)));
        Assert.Empty(ShipPreview.Search(plan.Rows, "robin"));
    }

    [Fact]
    public void Disabled_people_unknown_accounts_and_people_in_no_linked_group_are_told_apart()
    {
        var off = _ship.Person("off", enabled: false);
        var none = _ship.Person("none");
        var stays = _ship.Person("stays");
        var locked = _ship.Person("locked", locked: true);
        var family = _ship.Group("Family", [off, stays, locked]);

        var plan = Plan([Link(GroupLevels.User, family)],
            Account(1, "off", GroupLevels.User, off), Account(2, "none", GroupLevels.User, none), Account(3, "stays", GroupLevels.User, stays) with { Disabled = true },
            Account(4, "stranger", GroupLevels.User) with { HasOwnPassword = true }, Account(5, "locked", GroupLevels.User, locked) with { HasOwnPassword = true });

        Assert.Equal(ShipOutcome.LosesAccess, Row(plan, "off").Outcome);
        Assert.Equal(ShipOutcome.NotInLinkedGroup, Row(plan, "none").Outcome);
        Assert.Equal(ShipOutcome.StaysDisabled, Row(plan, "stays").Outcome);
        Assert.Equal(ShipOutcome.LosesAccess, Row(plan, "stranger").Outcome);
        // Somebody without access has no way in to lose.
        Assert.Equal(["locked"], plan.PasswordUsers);
        // A lockout only stops new sign-ins.
        Assert.Equal((ShipOutcome.NoChange, GroupLevels.User), (Row(plan, "locked").Outcome, Row(plan, "locked").After!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nobody_loses_a_level_because_its_group_or_a_group_inside_it_is_missing(bool nested)
    {
        var alex = _ship.Person("alex");
        var off = _ship.Person("off", enabled: false);
        var robin = _ship.Person("robin");
        var inner = _ship.Group("Night shift", [alex, off]);
        var admins = _ship.Group("Admins", [robin], [inner]);
        var link = Link(GroupLevels.Admin, admins);
        link.Nested = [.. ShipPlanner.Resolve(_ship.Snapshot(), link).State.Nested];
        ShipPlanAccount[] accounts =
        [
            Account(1, "alex", GroupLevels.Admin, alex) with { Tokens = ["backup script"] }, Account(2, "off", GroupLevels.Admin, off),
            // Only in the missing group, so SHIP no longer mentions them at all.
            Account(3, "gone", GroupLevels.Admin, Guid.NewGuid()),
        ];

        _ship.Drop(nested ? inner : admins);
        var plan = Plan([link], accounts);

        Assert.True(Assert.Single(plan.Levels).Frozen);
        Assert.Equal((ShipOutcome.CantTell, GroupLevels.Admin), (Row(plan, "alex").Outcome, Row(plan, "alex").After!.Value));
        Assert.Equal((ShipOutcome.CantTell, GroupLevels.Admin), (Row(plan, "gone").Outcome, Row(plan, "gone").After!.Value));
        Assert.Equal(ShipOutcome.LosesAccess, Row(plan, "off").Outcome);
        Assert.Empty(plan.StoppedTokens);
    }

    [Fact]
    public void A_missing_family_group_doesnt_keep_an_admin_an_admin()
    {
        var alex = _ship.Person("alex");
        var admins = _ship.Group("Admins", [_ship.Person("robin")]);

        var plan = Plan([Link(GroupLevels.Admin, admins), Link(GroupLevels.User, Guid.NewGuid())], Account(1, "alex", GroupLevels.Admin, alex) with { Tokens = ["backup script"] });

        Assert.Equal((ShipOutcome.CantTell, GroupLevels.User), (Row(plan, "alex").Outcome, Row(plan, "alex").After!.Value));
        Assert.Equal(("backup script", "alex"), Assert.Single(plan.StoppedTokens));
    }

    [Fact]
    public void A_group_that_is_listed_but_no_longer_inside_was_taken_out_on_purpose()
    {
        var alex = _ship.Person("alex");
        var inner = _ship.Group("Night shift", [alex]);
        var admins = _ship.Group("Admins", [_ship.Person("robin")]);
        var link = Link(GroupLevels.Admin, admins);
        link.Nested = [new ShipNestedGroup { Id = inner, Name = "Night shift" }];

        var plan = Plan([link], Account(1, "alex", GroupLevels.Admin, alex));

        Assert.False(Assert.Single(plan.Levels).Frozen);
        Assert.Equal(ShipOutcome.NotInLinkedGroup, Row(plan, "alex").Outcome);
    }

    private ShipPlan Plan(ShipLevelLink[] links, params ShipPlanAccount[] accounts) => ShipPlanner.Plan(_ship.Snapshot(), links, accounts);

    private static ShipPlanRow Row(ShipPlan plan, string name) => Assert.Single(plan.Rows, r => r.Name == name);

    private static ShipLevelLink Link(int level, Guid group) => new() { GroupId = level, ShipGroupId = group };

    private static ShipPlanAccount Account(int id, string username, int level, params Guid[] shipIds) =>
        new(id, username, null, null, level, false, true, false, shipIds, []);
}
