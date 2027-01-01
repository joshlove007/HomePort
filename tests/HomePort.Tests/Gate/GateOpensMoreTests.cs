using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Gate;

/// <summary>A change to an app asks when it lets somebody in without signing in who wasn't let in before (docs/gate.md "Path rules").</summary>
public sealed class GateOpensMoreTests
{
    [Theory]
    // A sign-in rule gone, changed or moved, where the app itself lets the LAN in.
    [InlineData(GateMode.Lan, "/admin=SignIn", "", true)]
    [InlineData(GateMode.LanOnly, "/admin=SignIn", "", true)]
    [InlineData(GateMode.Gate, "/admin=SignIn", "", false)]
    [InlineData(GateMode.Lan, "/admin=SignIn", "/admin=App", true)]
    [InlineData(GateMode.LanOnly, "/admin=SignIn", "/admin=App", true)]
    [InlineData(GateMode.Gate, "/admin=SignIn", "/admin=App", false)]
    [InlineData(GateMode.Lan, "/admin=SignIn", "/admin/users=SignIn", true)]
    [InlineData(GateMode.Lan, "/admin/users=SignIn", "/admin=SignIn", false)]
    [InlineData(GateMode.Lan, "/admin=SignIn", "/Admin=SignIn", true)]
    [InlineData(GateMode.Lan, "/admin=SignIn", "/admin=LanOnly", true)]
    // Under and over another rule.
    [InlineData(GateMode.Gate, "/a=LanOnly,/a/b=SignIn", "/a=LanOnly", true)]
    [InlineData(GateMode.Gate, "/a=SignIn,/a/b=LanOnly", "/a/b=LanOnly", false)]
    [InlineData(GateMode.Lan, "/a=SignIn,/a/b=SignIn", "/a=SignIn", false)]
    [InlineData(GateMode.Lan, "/a=SignIn", "/a=SignIn,/a/b=App", true)]
    [InlineData(GateMode.Lan, "/a=SignIn,/a/b=App", "/a=SignIn", false)]
    [InlineData(GateMode.Lan, "/a=SignIn,/a/b=LanOnly", "/a/b=LanOnly", true)]
    // The order they're typed in doesn't matter.
    [InlineData(GateMode.Lan, "/a=SignIn,/a/b=App", "/a/b=App,/a=SignIn", false)]
    // Nothing new: already open to the LAN, or only narrower.
    [InlineData(GateMode.Lan, "", "/feed=LanOnly", false)]
    [InlineData(GateMode.LanOnly, "", "/feed=Public", false)]
    [InlineData(GateMode.Lan, "/feed=LanOnly", "", false)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", "", false)]
    [InlineData(GateMode.Gate, "", "/feed=LanOnly", true)]
    [InlineData(GateMode.Gate, "", "/feed=Public", true)]
    // With rules that differ only in capitals, also in part, any change to them asks, whatever it does.
    [InlineData(GateMode.Open, "/a=SignIn,/a/u/b=Public,/A/u/b/c=Public,/z/U=Public", "/A=SignIn,/a/u/B=SignIn,/A/u/b/c=Public,/z/U=Public", true)]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public", "/a/b=SignIn,/A/c=Public", true)]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public", "/a/b=Public", true)]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public", "/a/b=Public,/A/c=Public", false)]
    // So do letters whose capitals aren't plain.
    [InlineData(GateMode.Gate, "/\u00fcber=SignIn", "", true)]
    // Spelled another way, a path gets the answers of both rules.
    [InlineData(GateMode.Gate, "/feed=LanOnly", "/Feed=LanOnly", true)]
    public void Taking_a_sign_in_away_asks(GateMode mode, string before, string after, bool asks) =>
        Assert.Equal(asks, Asks(App(mode, before), App(mode, after)));

    [Fact]
    public void So_does_a_path_taken_off_the_list_that_needs_sign_in()
    {
        var (before, after) = (App(GateMode.Paths, "/=LanOnly", ["/admin", "/admin/users"]), App(GateMode.Paths, "/=LanOnly", ["/admin/users"]));
        before.PathRules.Add(new GatePathRule { Prefix = "/admin", Access = GatePathAccess.App });
        after.PathRules.Add(new GatePathRule { Prefix = "/admin", Access = GatePathAccess.App });

        Assert.True(Asks(before, after));
        Assert.False(Asks(after, before));
    }

    [Theory]
    [InlineData(GateMode.Open, "", true)]
    [InlineData(GateMode.Lan, "", true)]
    [InlineData(GateMode.LanOnly, "", true)]
    [InlineData(GateMode.Gate, "/feed=Public", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", true)]
    [InlineData(GateMode.Gate, "/feed=SignIn", false)]
    public void Turning_on_an_app_counts_as_if_nobody_reached_it_before(GateMode mode, string rules, bool asks)
    {
        Assert.Equal(asks, Asks(App(mode, rules, on: false), App(mode, rules)));
        Assert.False(Asks(App(mode, rules), App(mode, rules, on: false)));
        Assert.False(Asks(App(mode, rules, on: false), App(mode, rules, on: false)));
    }

    [Fact]
    public void Changing_an_app_that_stays_off_asks_as_if_it_were_on() =>
        Assert.True(Asks(App(GateMode.Lan, "/admin=SignIn", on: false), App(GateMode.Lan, "", on: false)));

    [Fact]
    public void It_agrees_with_asking_the_gate_for_every_path_and_with_mixed_capitals_rather_asks_too_often()
    {
        string[] names = ["a", "A", "b", "B"];
        string[] paths = ["/", .. names.SelectMany(a => (string[])[$"/{a}", .. names.SelectMany(b => (string[])[$"/{a}/{b}", .. names.Select(c => $"/{a}/{b}/{c}")])])];
        string[] asked = [.. paths, .. paths.Select(path => path.TrimEnd('/') + "/other"), "/%", "/a//b"];
        string[] all = [.. paths.Skip(1)];
        var random = new Random(20261231);
        var (opened, same, mixed) = (0, 0, 0);
        for (var round = 0; round < 6000; round++)
        {
            // Half the rounds write each letter one way only.
            string[] kept = random.GetItems(["ab", "aB", "Ab", "AB"], 1);
            var prefixes = round % 2 == 0 ? all : [.. all.Where(path => path.All(c => c == '/' || kept[0].Contains(c)))];
            var mode = random.GetItems([GateMode.Gate, GateMode.Lan, GateMode.LanOnly, GateMode.Paths, GateMode.Open], 1)[0];
            var (before, after) = (Any(mode, prefixes, random), Any(mode, prefixes, random));
            var (then, now) = (Route(before), Route(after));
            var words = $"{mode}: {Words(before)} -> {Words(after)}";
            var expected = asked.Where(path => Free(now, path).Except(Free(then, path)).Any()).ToList();

            var mixes = MixesCapitals([.. Named(before), .. Named(after)]);
            var asks = Asks(before, after);
            if (mixes)
            {
                Assert.True(asks || expected.Count == 0, $"{words}: {string.Join(' ', expected.Take(5))}");
                mixed++;
                continue;
            }

            Assert.True(expected.Count > 0 == asks, $"{words}: {string.Join(' ', expected.Take(5))}");
            _ = expected.Count > 0 ? opened++ : same++;
        }

        Assert.True(opened > 300 && same > 300 && mixed > 300, $"{opened} opened something, {same} didn't, {mixed} mixed capitals");

        static GatedApp Any(GateMode mode, string[] prefixes, Random random) => App(mode,
            string.Join(',', random.GetItems(prefixes, random.Next(5)).DistinctBy(p => p.ToUpperInvariant()).Select(p => $"{p}={random.GetItems(Enum.GetValues<GatePathAccess>(), 1)[0]}")),
            mode == GateMode.Paths ? [.. random.GetItems(prefixes, random.Next(1, 3)).DistinctBy(p => p.ToUpperInvariant())] : []);

        static IEnumerable<string> Named(GatedApp app) => [.. app.PathPrefixes, .. app.PathRules.Select(r => r.Prefix)];

        static bool MixesCapitals(string[] named)
        {
            string[] starts = [.. named.SelectMany(path => Enumerable.Range(1, path.Length).Where(end => end == path.Length || path[end] == '/').Select(end => path[..end])).Distinct()];
            return starts.Distinct(StringComparer.OrdinalIgnoreCase).Count() < starts.Length;
        }

        static string Words(GatedApp app) => $"[{string.Join(' ', app.PathPrefixes)}] {string.Join(' ', app.PathRules.Select(r => $"{r.Prefix}={r.Access}"))}";

        // Who gets in without signing in, by the gate's own answer.
        static IEnumerable<string> Free(GateRoute route, string path)
        {
            var access = GatePathRules.Access(route, new PathString(path));
            return ((string[])["home", "away"]).Where(from => !access.Refuses(from == "home") && !access.NeedsSignIn(from == "home"));
        }
    }

    [Fact]
    public void Many_rules_under_each_other_are_answered_quickly()
    {
        static string Rules(string last) => string.Join(',', Enumerable.Range(1, GatePathRules.MaxRules).Select(depth =>
            $"{string.Concat(Enumerable.Repeat("/ab", depth))}={(depth == GatePathRules.MaxRules ? last : "SignIn")}"));
        var (before, after) = (App(GateMode.Lan, Rules("SignIn")), App(GateMode.Lan, Rules("App")));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.True(Asks(before, after));
        Assert.False(Asks(after, before));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    private static bool Asks(GatedApp before, GatedApp after)
    {
        using var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>().UseSqlite("Data Source=:memory:").Options);
        db.Attach(before);
        (before.Enabled, before.Mode, before.PathPrefixes, before.PathRules) = (after.Enabled, after.Mode, after.PathPrefixes, after.PathRules);
        db.ChangeTracker.DetectChanges();
        return GateAdmin.Asks(db, before, null).Contains(ConfirmGroup.AppAccess);
    }

    private static GateRoute Route(GatedApp app) => GateConfig.ToRoute(app, [], null, [], 0)!;

    private static GatedApp App(GateMode mode, string rules, string[]? signInPaths = null, bool on = true) => new()
    {
        Id = 1,
        Host = "app.example.com",
        BackendUrl = "http://192.168.0.20/",
        Mode = mode,
        PathPrefixes = [.. signInPaths ?? []],
        Enabled = on,
        PathRules = [.. rules.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(rule => rule.Split('=')).Select(rule => new GatePathRule { Prefix = rule[0], Access = Enum.Parse<GatePathAccess>(rule[1]) })],
    };
}
