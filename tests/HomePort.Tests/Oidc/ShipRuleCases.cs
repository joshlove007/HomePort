using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Tests.Oidc;

/// <summary>What must come out for one account: the level it ends up with (null: no access), who it belongs to if anybody, and whether an Admin must sort something out.</summary>
internal sealed record ShipRuleExpected(int? Level, Guid? Person, bool Conflict = false)
{
    /// <summary>Only once an Admin says it's the same person. Until then the account stays as it is.</summary>
    public bool Tick { get; init; }
}

/// <summary>
/// One thing that happens to "jamie", in SHIP or here, and what the account must be after HomePort read SHIP again: its
/// level, or null when nobody gets in. <paramref name="Asks"/>: an Admin is asked whether it's the same person.
/// </summary>
internal sealed record ShipOrderStep(string What, int? Level, bool Asks = false);

/// <summary>What happens one after the other. <paramref name="Known"/>: HomePort knows by id that the account is theirs. Otherwise SHIP doesn't have them yet.</summary>
internal sealed record ShipOrder(bool Known, int Level, ShipOrderStep[] Steps);

internal sealed record ShipRuleCase(ShipLevelLink[] Links, ShipPlanAccount[] Accounts, Dictionary<int, ShipRuleExpected> Expected) : IDisposable
{
    public required FakeShipFeed Ship { get; init; }

    /// <summary>What happens in SHIP once HomePort has read it.</summary>
    public Action? Then { get; init; }

    public void Dispose() => Ship.Dispose();
}

/// <summary>
/// Rules that hold for the preview and for everything that later applies it: losing access or a level wins over any
/// conflict, a SHIP id decides who somebody is whatever SHIP's address, and a doubtful user name alone never takes access
/// away. Each case is a feed, the accounts and what must become of them, so a test of the applying code can run the same.
/// </summary>
internal static class ShipRuleCases
{
    public static TheoryData<string> Names => [.. All.Keys];

    public static ShipRuleCase Get(string name) => All[name](new FakeShipFeed());

    /// <summary>The cases where it matters what HomePort knew before: <see cref="ShipRuleCase.Then"/> happens in SHIP after the first read.</summary>
    public static TheoryData<string> LaterNames => [.. Later.Keys];

    public static ShipRuleCase GetLater(string name, FakeShipFeed ship) => Later[name](ship);

    public static TheoryData<string> OrderNames => [.. Orders.Keys];

    public static ShipOrder GetOrder(string name) => Orders[name];

    // HomePort follows SHIP from the start, unless the first step says otherwise.
    private static readonly Dictionary<string, ShipOrder> Orders = new(StringComparer.Ordinal)
    {
        // Only an Admin's yes gives an old account to somebody new, whatever SHIP says about them in the meantime.
        ["new in SHIP, and the group comes later"] = new(false, GroupLevels.Admin,
            [new("new without a group", null, true), new("read again", null, true), new("in Family", null, true), new("ticked", GroupLevels.User)]),
        ["new in SHIP, but disabled at first"] = new(false, GroupLevels.User,
            [new("new and disabled", null, true), new("enabled", null, true), new("in Family", null, true), new("ticked", GroupLevels.User)]),
        ["ticked before there's a group"] = new(false, GroupLevels.User,
            [new("new without a group", null, true), new("ticked", null), new("in Family", GroupLevels.User)]),
        ["out of the group for one read while it waits, then an Admin"] = new(false, GroupLevels.Admin,
            [new("new without a group", null, true), new("in Family", null, true), new("without a group", null, true), new("in Admins", null, true)]),
        ["turned off and on while it waits"] = new(false, GroupLevels.User,
            [new("new without a group", null, true), new("off, keep", null), new("in Family", null), new("on", null, true), new("read again", null, true), new("ticked", GroupLevels.User)]),
        ["put back and on again while it waits"] = new(false, GroupLevels.Admin,
            [new("new without a group", null, true), new("off, put back", GroupLevels.Admin), new("in Family", GroupLevels.Admin), new("on", null, true), new("without a group", null, true), new("in Admins", null, true)]),
        ["disabled by hand before, and not enabled by hand while nobody said whose it is"] = new(false, GroupLevels.User,
            [new("off, put back", GroupLevels.User), new("disabled by hand", null), new("new without a group", null), new("on, not named", null, true), new("in Family", null, true), new("not enabled by hand", null, true), new("read again", null, true)]),

        // Whoever was shut out gets what SHIP gives now, and never what they had.
        ["an Admin shut out with others comes back as a User"] = new(true, GroupLevels.Admin,
            [new("disabled with three others", null), new("in Family, not in Admins", null), new("enabled", GroupLevels.User)]),
        ["an Admin shut out with others comes back without a group"] = new(true, GroupLevels.Admin,
            [new("disabled with three others", null), new("without a group", null), new("enabled", null), new("in Family", GroupLevels.User)]),

        // Whoever is blocked when it's turned on stays blocked, until an Admin says yes.
        ["blocked by hand before, enabled by hand while it was on, and put back"] = new(true, GroupLevels.User,
            [new("off, put back", GroupLevels.User), new("disabled by hand", null), new("on", null), new("enabled by hand", GroupLevels.User), new("off, put back", null), new("on", null), new("read again", null)]),
        ["blocked by hand before, and ticked"] = new(true, GroupLevels.User,
            [new("off, keep", GroupLevels.User), new("disabled by hand", null), new("on, ticked", GroupLevels.User), new("read again", GroupLevels.User)]),
        ["disabled in SHIP, kept, and enabled there before it's on again"] = new(true, GroupLevels.User,
            [new("disabled", null), new("off, keep", null), new("enabled", null), new("on", null), new("read again", null), new("enabled by hand", GroupLevels.User)]),
        ["disabled in SHIP, and enabled there after it's on again"] = new(true, GroupLevels.User,
            [new("disabled", null), new("off, keep", null), new("on, not named", null), new("enabled", null), new("enabled by hand", GroupLevels.User)]),
    };

    // "Admins" has "Night" inside. Alex is an Admin only through Night, Robin and Sam directly.
    private static readonly Dictionary<string, Func<FakeShipFeed, ShipRuleCase>> Later = new(StringComparer.Ordinal)
    {
        ["a group inside was taken out"] = ship => Nested(ship, (night, _) => ship.Drop(night), alex: null, sam: GroupLevels.Admin),
        ["a group inside is no longer shared"] = ship => Nested(ship, (night, _) =>
        {
            ship.Reasons[night] = "out-of-scope";
            ship.Drop(night);
        }, alex: null, sam: GroupLevels.Admin),
        ["a group inside is just missing"] = ship => Nested(ship, (night, _) => Vanish(ship, night), alex: GroupLevels.Admin, sam: GroupLevels.Admin),
        ["a group inside is just missing, and somebody was taken out of the group itself"] = ship => Nested(ship, (night, sam) =>
        {
            Vanish(ship, night);
            ship.Leave("Admins", sam);
        }, alex: GroupLevels.Admin, sam: null),
        ["a group inside was taken out, and somebody left the group itself"] = ship => Nested(ship, (night, sam) =>
        {
            ship.Drop(night);
            ship.Leave("Admins", sam);
        }, alex: null, sam: null),
        ["the level's own group is just missing"] = ship =>
        {
            var rule = Nested(ship, (_, _) => { }, alex: GroupLevels.Admin, sam: GroupLevels.Admin);
            return rule with
            {
                Then = () =>
                {
                    rule.Then!();
                    Vanish(ship, rule.Links[0].ShipGroupId);
                },
            };
        },
    };

    // Without a word: only a full answer shows it, and nobody says why.
    private static void Vanish(FakeShipFeed ship, Guid group)
    {
        ship.Drop(group);
        ship.ForgetCursors();
    }

    private static ShipRuleCase Nested(FakeShipFeed ship, Action<Guid, Guid> then, int? alex, int? sam)
    {
        Guid[] people = [ship.Person("alex"), ship.Person("sam"), ship.Person("robin"), ship.Person("off")];
        var night = ship.Group("Night", [people[0], people[3]]);
        var admins = ship.Group("Admins", [people[1], people[2]], [night]);
        return new ShipRuleCase(
            [new() { GroupId = GroupLevels.Admin, ShipGroupId = admins }],
            [
                Account(1, "alex", GroupLevels.Admin, people[0]), Account(2, "sam", GroupLevels.Admin, people[1]), Account(3, "robin", GroupLevels.Admin, people[2]),
                Account(4, "off", GroupLevels.Admin, people[3]),
            ],
            new Dictionary<int, ShipRuleExpected>
            {
                [1] = new(alex, people[0]),
                [2] = new(sam, people[1]),
                [3] = new(GroupLevels.Admin, people[2]),
                // Disabled in SHIP at the same moment: that counts, whatever is missing.
                [4] = new(null, people[3]),
            })
        {
            Ship = ship,
            Then = () =>
            {
                ship.Items.Single(i => (string)i["id"]! == people[3].ToString())["enabled"] = false;
                then(night, people[1]);
            },
        };
    }

    private static readonly Dictionary<string, Func<FakeShipFeed, ShipRuleCase>> All = new(Mixes(), StringComparer.Ordinal)
    {
        ["disabled, and the new user name is taken"] = ship =>
        {
            var alex = ship.Person("robin", enabled: false);
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "robin", GroupLevels.User)], new ShipRuleExpected(null, alex));
        },
        ["in no linked group, and the new user name is taken"] = ship =>
        {
            var alex = ship.Person("robin");
            return Case(ship, [], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "robin", GroupLevels.User)], new ShipRuleExpected(null, alex));
        },
        ["a lower level, and the new user name is taken"] = ship =>
        {
            var alex = ship.Person("robin");
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "robin", GroupLevels.User)], new ShipRuleExpected(GroupLevels.User, alex, Conflict: true));
        },
        ["disabled, and tied to two accounts"] = ship =>
        {
            var alex = ship.Person("alex", enabled: false);
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "alex2", GroupLevels.User, alex)], new ShipRuleExpected(null, alex), new ShipRuleExpected(null, alex));
        },
        ["renamed after SHIP's address changed"] = ship =>
        {
            var alex = ship.Person("alexandra");
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.User) with { OldShipIds = [alex] }], new ShipRuleExpected(GroupLevels.User, alex));
        },
        ["the name went to somebody else after SHIP's address changed"] = ship =>
        {
            var other = ship.Person("alex");
            return Case(ship, [other], [Account(1, "alex", GroupLevels.Admin) with { OldShipIds = [Guid.NewGuid()] }], new ShipRuleExpected(null, null));
        },
        ["blocked by SHIP before, and the name is all that ties it to somebody"] = ship =>
        {
            var jamie = ship.Person("jamie", email: "someone.new@example.com");
            return Case(ship, [jamie], [Account(1, "jamie", GroupLevels.User) with { Disabled = true, BlockedByShip = true }], new ShipRuleExpected(GroupLevels.User, jamie) { Tick = true });
        },
        ["blocked by SHIP before, and it's them by their id"] = ship =>
        {
            var jamie = ship.Person("jamie");
            return Case(ship, [jamie], [Account(1, "jamie", GroupLevels.User, jamie) with { Disabled = true, BlockedByShip = true }], new ShipRuleExpected(GroupLevels.User, jamie));
        },
        ["disabled by an Admin's hand, and it's them by their id"] = ship =>
        {
            var jamie = ship.Person("jamie");
            return Case(ship, [jamie], [Account(1, "jamie", GroupLevels.User, jamie) with { Disabled = true }], new ShipRuleExpected(null, jamie));
        },
        ["disabled by an Admin's hand, with the same user name"] = ship =>
        {
            var jamie = ship.Person("jamie");
            return Case(ship, [jamie], [Account(1, "jamie", GroupLevels.User) with { Disabled = true }], new ShipRuleExpected(null, jamie));
        },
        ["signed in again after moving to another directory"] = ship =>
        {
            var alex = ship.Person("alex");
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.User, alex) with { OldShipIds = [Guid.NewGuid()] }], new ShipRuleExpected(GroupLevels.User, alex));
        },
    };

    /// <summary>
    /// One account, "alex", an Admin, in every mix of how it's tied to a person, what SHIP says about that person, and a
    /// second id that disagrees. The second person, "zed", is a User in SHIP.
    /// </summary>
    private static Dictionary<string, Func<FakeShipFeed, ShipRuleCase>> Mixes()
    {
        const string link = "sign-in link", directory = "directory id", old = "link at an old address", name = "trusted name", doubtful = "doubtful name";
        const string none = "no other id", noLink = "a link to nobody listed", noDirectory = "a directory id nobody has", noOld = "an old link to nobody listed",
            otherLink = "a link to somebody else", otherDirectory = "somebody else's directory id";
        var mixes = new Dictionary<string, Func<FakeShipFeed, ShipRuleCase>>();
        foreach (var by in new[] { link, directory, old, name, doubtful })
        {
            foreach (var other in new[] { none, noLink, noDirectory, noOld, otherLink, otherDirectory })
            {
                // An account has one directory id.
                if (by == directory && (other is noDirectory or otherDirectory))
                {
                    continue;
                }

                foreach (var state in new[] { "Admin in SHIP", "User in SHIP", "disabled in SHIP", "in no linked group" })
                {
                    mixes[$"{by}, {other}, {state}"] = ship =>
                    {
                        var alex = ship.Person("alex", enabled: state != "disabled in SHIP");
                        var zed = ship.Person("zed");
                        var stranger = Guid.NewGuid();
                        int? own = state switch { "Admin in SHIP" => GroupLevels.Admin, "User in SHIP" => GroupLevels.User, _ => null };
                        Guid[] links = [.. by == link ? [alex] : Array.Empty<Guid>(), .. other == noLink ? [stranger] : other == otherLink ? [zed] : Array.Empty<Guid>()];
                        Guid[] olds = [.. by == old ? [alex] : Array.Empty<Guid>(), .. other == noOld ? [stranger] : Array.Empty<Guid>()];
                        var account = Account(1, "alex", GroupLevels.Admin, links) with
                        {
                            NameTrusted = by != doubtful,
                            OldShipIds = olds,
                            DirectoryId = by == directory ? alex : other == noDirectory ? stranger : other == otherDirectory ? zed : null,
                        };
                        var expected = (by is name or doubtful, other) switch
                        {
                            // Tied by nothing but the name.
                            (true, none) => by == name ? new ShipRuleExpected(own, alex) : new ShipRuleExpected(GroupLevels.Admin, alex, Conflict: true),
                            // Its id says it's somebody else, so the name doesn't count.
                            (true, otherLink or otherDirectory) => new ShipRuleExpected(GroupLevels.User, zed),
                            (true, _) => new ShipRuleExpected(null, null),
                            // Either of the two: never more than the better one has.
                            (false, otherLink or otherDirectory) => new ShipRuleExpected(own ?? GroupLevels.User, alex, Conflict: true),
                            // SHIP itself gave that link, so it's in doubt, but alex losing access still counts.
                            (false, noLink) => new ShipRuleExpected(own, alex, Conflict: own is not null),
                            // Those ids say nothing about today's directory.
                            _ => new ShipRuleExpected(own, alex),
                        };
                        return Case(ship, own == GroupLevels.User ? [alex, zed] : [zed], [account], own == GroupLevels.Admin ? [alex] : [], expected);
                    };
                }
            }
        }

        return mixes;
    }

    private static ShipRuleCase Case(FakeShipFeed ship, Guid[] members, ShipPlanAccount[] accounts, params ShipRuleExpected[] expected) => Case(ship, members, accounts, [], expected);

    // Everyone in members is in the group for the User level. The Admin level has somebody else, so it's never empty.
    private static ShipRuleCase Case(FakeShipFeed ship, Guid[] members, ShipPlanAccount[] accounts, Guid[] admins, params ShipRuleExpected[] expected)
    {
        ShipLevelLink[] links =
        [
            new() { GroupId = GroupLevels.Admin, ShipGroupId = ship.Group("Admins", [ship.Person("keeper", email: "keeper@example.com"), .. admins]) },
            new() { GroupId = GroupLevels.User, ShipGroupId = ship.Group("Family", members) },
        ];
        return new ShipRuleCase(links, accounts, expected.Select((e, i) => (e, i)).ToDictionary(x => x.i + 1, x => x.e)) { Ship = ship };
    }

    private static ShipPlanAccount Account(int id, string username, int level, params Guid[] shipIds) =>
        new(id, username, null, null, level, false, true, false, shipIds, [$"token of {username}"]);
}
