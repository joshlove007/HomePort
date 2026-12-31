using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Tests.Oidc;

/// <summary>What must come out for one account: the level it ends up with (null: no access) and who it belongs to, if anybody.</summary>
internal sealed record ShipRuleExpected(int? Level, Guid? Person);

internal sealed record ShipRuleCase(ShipLevelLink[] Links, ShipPlanAccount[] Accounts, Dictionary<int, ShipRuleExpected> Expected) : IDisposable
{
    public required FakeShipFeed Ship { get; init; }

    public void Dispose() => Ship.Dispose();
}

/// <summary>
/// Rules that hold for the preview and for everything that later applies it: disabled in SHIP wins over any trouble with
/// a name, and a SHIP id decides who somebody is, whatever SHIP's address. Each case is a feed, the accounts and what must
/// become of them, so a test of the applying code can run the same ones.
/// </summary>
internal static class ShipRuleCases
{
    public static TheoryData<string> Names => [.. All.Keys];

    public static ShipRuleCase Get(string name) => All[name](new FakeShipFeed());

    private static readonly Dictionary<string, Func<FakeShipFeed, ShipRuleCase>> All = new(StringComparer.Ordinal)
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
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "robin", GroupLevels.User)], new ShipRuleExpected(GroupLevels.User, alex));
        },
        ["disabled, and tied to two accounts"] = ship =>
        {
            var alex = ship.Person("alex", enabled: false);
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin, alex), Account(2, "alex2", GroupLevels.User, alex)], new ShipRuleExpected(null, alex), new ShipRuleExpected(null, alex));
        },
        ["disabled, and nobody vouched for the account's name"] = ship =>
        {
            var alex = ship.Person("alex", enabled: false);
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.Admin) with { NameTrusted = false }], new ShipRuleExpected(null, alex));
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
        ["signed in again after moving to another directory"] = ship =>
        {
            var alex = ship.Person("alex");
            return Case(ship, [alex], [Account(1, "alex", GroupLevels.User, alex) with { OldShipIds = [Guid.NewGuid()] }], new ShipRuleExpected(GroupLevels.User, alex));
        },
    };

    // Everyone in members is in the group for the User level. The Admin level has somebody else, so it's never empty.
    private static ShipRuleCase Case(FakeShipFeed ship, Guid[] members, ShipPlanAccount[] accounts, params ShipRuleExpected[] expected)
    {
        ShipLevelLink[] links =
        [
            new() { GroupId = GroupLevels.Admin, ShipGroupId = ship.Group("Admins", [ship.Person("keeper", email: "keeper@example.com")]) },
            new() { GroupId = GroupLevels.User, ShipGroupId = ship.Group("Family", members) },
        ];
        return new ShipRuleCase(links, accounts, expected.Select((e, i) => (e, i)).ToDictionary(x => x.i + 1, x => x.e)) { Ship = ship };
    }

    private static ShipPlanAccount Account(int id, string username, int level, params Guid[] shipIds) =>
        new(id, username, null, null, level, false, true, false, shipIds, [$"token of {username}"]);
}
