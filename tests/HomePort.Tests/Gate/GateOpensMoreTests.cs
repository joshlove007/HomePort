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
    // Nobody from outside reached it, and now they do once they've signed in.
    [InlineData(GateMode.Lan, "/feed=LanOnly", "", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", "", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", "/feed=SignIn", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", "/feed/x=LanOnly", true)]
    [InlineData(GateMode.LanOnly, "/feed=LanOnly", "", false)]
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
        Assert.False(Asks(App(mode, rules, on: false), App(mode, rules, on: false)));
    }

    // Another proxy that asks with app=auto lets anyone signed in to an app that's off, and here nobody from outside got in.
    [Theory]
    [InlineData(GateMode.Open, "", false)]
    [InlineData(GateMode.Lan, "", false)]
    [InlineData(GateMode.Gate, "/feed=Public,/admin=SignIn", false)]
    [InlineData(GateMode.LanOnly, "", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", true)]
    public void Turning_an_app_off_only_asks_when_it_kept_people_away_from_home_out(GateMode mode, string rules, bool asks)
    {
        Assert.Equal(asks, Asks(App(mode, rules), App(mode, rules, on: false)));
        var path = App(mode, rules);
        path.PathPrefix = "/app";
        var off = App(mode, rules, on: false);
        off.PathPrefix = "/app";
        Assert.Null(GateReach.Loosened(path, off, [], []));
    }

    [Theory]
    [InlineData(GateMode.Open, GateMode.Gate, false)]
    [InlineData(GateMode.Open, GateMode.Lan, false)]
    [InlineData(GateMode.Open, GateMode.LanOnly, false)]
    [InlineData(GateMode.Lan, GateMode.Gate, false)]
    [InlineData(GateMode.Lan, GateMode.LanOnly, false)]
    [InlineData(GateMode.Paths, GateMode.Gate, false)]
    [InlineData(GateMode.Gate, GateMode.Paths, true)]
    [InlineData(GateMode.Gate, GateMode.Lan, true)]
    [InlineData(GateMode.Gate, GateMode.LanOnly, true)]
    [InlineData(GateMode.Gate, GateMode.Open, true)]
    [InlineData(GateMode.LanOnly, GateMode.Gate, true)]
    [InlineData(GateMode.LanOnly, GateMode.Lan, true)]
    [InlineData(GateMode.LanOnly, GateMode.Open, true)]
    // Stricter for most of it, and its listed paths open at home.
    [InlineData(GateMode.Paths, GateMode.LanOnly, true)]
    public void Another_mode_asks_when_it_is_less_strict_somewhere(GateMode before, GateMode after, bool asks)
    {
        Assert.Equal(asks, Asks(App(before, "", Paths(before)), App(after, "", Paths(after))));
        // Off in between doesn't hide it.
        Assert.Equal(asks || before == GateMode.LanOnly || after is not GateMode.Gate, Asks(App(before, "", Paths(before), on: false), App(after, "", Paths(after))));

        static string[] Paths(GateMode mode) => mode == GateMode.Paths ? ["/admin"] : [];
    }

    [Fact]
    public void Stricter_in_one_place_and_less_strict_in_another_asks()
    {
        Assert.True(Asks(App(GateMode.Open, ""), App(GateMode.Gate, "/feed=LanOnly"), ["192.168.0.0/24"], ["192.168.0.0/23"]));
        Assert.True(Asks(App(GateMode.Lan, "/admin=SignIn"), App(GateMode.Gate, "/admin=LanOnly")));
        Assert.True(Asks(App(GateMode.Open, "/admin=LanOnly"), App(GateMode.Gate, "")));
        Assert.False(Asks(App(GateMode.Open, "/admin=LanOnly"), App(GateMode.Gate, "/admin=LanOnly")));
    }

    [Theory]
    [InlineData("192.168.0.0/24,10.1.0.0/24", "10.1.0.0/24,192.168.0.0/24", false)]
    [InlineData("192.168.0.0/24", "192.168.0.0/25", false)]
    [InlineData("192.168.0.0/24,10.1.0.0/24", "10.1.0.0/24", false)]
    [InlineData("192.168.0.7", "192.168.0.7/32", false)]
    [InlineData("192.168.0.0/24", "192.168.0.0/23", true)]
    [InlineData("192.168.0.0/24,10.1.0.0/24", "10.1.0.0/24,10.2.0.0/24", true)]
    // Without a list of its own it has the gate's: 192.168.0.0/23 here.
    [InlineData("", "192.168.1.0/24", false)]
    [InlineData("", "192.168.9.0/24", true)]
    [InlineData("192.168.1.0/24", "", true)]
    [InlineData("192.168.0.0/22", "", false)]
    [InlineData("192.168.0.0/23", "", false)]
    public void Its_own_networks_are_compared_as_they_count(string before, string after, bool asks) =>
        Assert.Equal(asks, Asks(App(GateMode.Lan, ""), App(GateMode.Lan, ""), List(before), List(after)));

    [Theory]
    // Together they're the same, or less.
    [InlineData("192.168.0.0/25,192.168.0.128/25,10.1.0.0/24", "192.168.0.0/24", true)]
    [InlineData("192.168.0.0/24", "192.168.0.0/25,192.168.0.128/25", true)]
    [InlineData("192.168.0.128/25,192.168.0.0/26,192.168.0.64/27,192.168.0.96/27", "192.168.0.0/24", true)]
    [InlineData("192.168.0.0/24,192.168.1.0/24", "192.168.0.128/25,192.168.1.0/25", true)]
    // One address is missing, or they're neighbours that don't make one network.
    [InlineData("192.168.0.0/25,192.168.0.128/26,192.168.0.192/27,192.168.0.224/28,192.168.0.240/29,192.168.0.248/30,192.168.0.252/31,192.168.0.254", "192.168.0.0/24", false)]
    [InlineData("192.168.0.0/25,192.168.0.128/26,192.168.0.192/27,192.168.0.224/28,192.168.0.240/29,192.168.0.248/30,192.168.0.252/31,192.168.0.254,192.168.0.255", "192.168.0.0/24", true)]
    [InlineData("192.168.1.0/24,192.168.2.0/24", "192.168.0.0/22", false)]
    [InlineData("192.168.0.0/24", "192.168.1.0/24", false)]
    [InlineData("192.168.0.0/24", "192.168.0.0/23", false)]
    [InlineData("10.0.0.6,10.0.0.7", "10.0.0.6/31", true)]
    [InlineData("10.0.0.5,10.0.0.6", "10.0.0.5/32,10.0.0.6/32", true)]
    [InlineData("10.0.0.5,10.0.0.6", "10.0.0.4/30", false)]
    [InlineData("0.0.0.0/1,128.0.0.0/1", "255.255.255.255,0.0.0.0", true)]
    [InlineData("0.0.0.0/1", "127.255.255.255,128.0.0.0", false)]
    [InlineData("fd00::/65,fd00:0:0:0:8000::/65", "fd00::/64", true)]
    [InlineData("fd00::/65,fd00:0:0:0:8000::/66", "fd00::/64", false)]
    [InlineData("fd00::2,fd00::3/128", "fd00::2/127", true)]
    [InlineData("fd00::1,fd00::2", "fd00::1/128,fd00::3", false)]
    [InlineData("fd00::1", "fd00::1/127", false)]
    // The last addresses: nothing comes after them, and it doesn't start over.
    [InlineData("255.255.255.254/31", "255.255.255.255", true)]
    [InlineData("255.255.255.254,255.255.255.255", "255.255.255.254/31", true)]
    [InlineData("255.255.255.255", "255.255.255.254/31", false)]
    [InlineData("255.255.255.255", "0.0.0.0", false)]
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:fffe,ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", "ffff:ffff:ffff:ffff:ffff:ffff:ffff:fffe/127", true)]
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", "ffff:ffff:ffff:ffff:ffff:ffff:ffff:fffe/127", false)]
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", "::", false)]
    [InlineData("::/1,8000::/1", "ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff,::", true)]
    // IPv4 written as IPv6 is IPv4, and no wide IPv6 network holds it.
    [InlineData("::ffff:192.168.0.0/121,::ffff:192.168.0.128/121", "192.168.0.0/24", true)]
    [InlineData("192.168.0.0/25,192.168.0.128/25", "::ffff:192.168.0.0/120", true)]
    [InlineData("192.168.0.7", "::ffff:192.168.0.7", true)]
    [InlineData("192.168.0.0/25", "::ffff:192.168.0.0/120", false)]
    [InlineData("::/1", "192.168.0.0/24", false)]
    [InlineData("0.0.0.0/1,128.0.0.0/1", "fd00::/64", false)]
    [InlineData("::fffe:0:0/97,::fffe:8000:0/97", "::fffe:0:0/95", false)]
    public void Networks_count_together(string before, string after, bool covered)
    {
        Assert.Equal(!covered, GateRules.AddsNetworks(List(after), List(before)));
        Assert.Equal(!covered, GateReach.Loosened(With(before), With(after), [], []) is not null);
        // The same when the app had the gate's list.
        Assert.Equal(!covered, GateReach.Loosened(App(GateMode.Lan, ""), With(after), GateRules.ParseNetworks(List(before)).Networks, []) is not null);

        static GatedApp With(string networks)
        {
            var app = App(GateMode.Lan, "");
            app.LanCidrs = [.. List(networks)];
            return app;
        }
    }

    [Theory]
    [InlineData("0.0.0.0/1,128.0.0.0/1", "0.0.0.0/0", true)]
    [InlineData("0.0.0.0/1,128.0.0.0/2", "0.0.0.0/0", false)]
    [InlineData("0.0.0.0/0", "0.0.0.0/0", true)]
    [InlineData("::/1,8000::/1", "::/0", true)]
    [InlineData("0.0.0.0/0", "::/0", false)]
    [InlineData("::/0", "0.0.0.0/0", false)]
    public void Also_everything(string networks, string network, bool covered) =>
        Assert.Equal(covered, HomeNetwork.Covers([.. List(networks).Select(System.Net.IPNetwork.Parse)], System.Net.IPNetwork.Parse(network)));

    [Fact]
    public void Networks_together_hold_what_each_address_says()
    {
        // All of 10.0.0.0/27 by address, against what the comparison says.
        var random = new Random(20270102);
        var (held, not) = (0, 0);
        for (var round = 0; round < 5000; round++)
        {
            System.Net.IPNetwork[] networks = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ => Any(random.Next(28, 33)))];
            var network = Any(random.Next(27, 33));
            var all = Enumerable.Range(0, 32).Select(last => new System.Net.IPAddress([10, 0, 0, (byte)last])).Where(network.Contains).All(address => networks.Any(own => own.Contains(address)));

            Assert.True(all == HomeNetwork.Covers(networks, network), $"{string.Join(' ', networks)} / {network}");
            _ = all ? held++ : not++;
        }

        Assert.True(held > 500 && not > 500, $"{held} {not}");

        System.Net.IPNetwork Any(int length) => new(new System.Net.IPAddress([10, 0, 0, (byte)(random.Next(32) >> (32 - length) << (32 - length))]), length);
    }

    [Theory]
    [InlineData(GateMode.Lan, "", true)]
    [InlineData(GateMode.LanOnly, "", true)]
    [InlineData(GateMode.Gate, "/feed=LanOnly", true)]
    [InlineData(GateMode.Open, "/feed=LanOnly", true)]
    [InlineData(GateMode.Gate, "/feed=SignIn", false)]
    [InlineData(GateMode.Paths, "", false)]
    [InlineData(GateMode.Open, "", false)]
    public void More_networks_only_ask_where_something_goes_by_the_LAN(GateMode mode, string rules, bool asks)
    {
        string[] signIn = mode == GateMode.Paths ? ["/admin"] : [];
        Assert.Equal(asks, Asks(App(mode, rules, signIn), App(mode, rules, signIn), ["192.168.9.0/24"], ["192.168.8.0/23"]));
        // Going by the LAN later asks then.
        Assert.True(Asks(App(GateMode.Gate, ""), App(GateMode.Lan, ""), ["192.168.8.0/23"], ["192.168.8.0/23"]));
        Assert.True(Asks(App(GateMode.Gate, ""), App(GateMode.Gate, "/feed=LanOnly"), ["192.168.8.0/23"], ["192.168.8.0/23"]));
    }

    [Theory]
    [InlineData(GateMode.Gate, "", GateMode.Open, "", "Once it's on, this lets anyone open app.example.com without signing in.")]
    [InlineData(GateMode.Gate, "", GateMode.Lan, "", "Once it's on, this lets everyone on your home network open app.example.com without signing in.")]
    [InlineData(GateMode.LanOnly, "", GateMode.Gate, "", "Once it's on, this lets people away from home reach app.example.com, or part of it, which only opened at home.")]
    [InlineData(GateMode.Gate, "/a=Public,/A/b=SignIn", GateMode.Gate, "/a=SignIn,/A/b=SignIn", "HomePort can't tell whether this lets somebody open part of app.example.com without signing in once it's on, because of how its paths are written.")]
    public void For_an_app_that_is_off_the_question_says_when(GateMode modeBefore, string before, GateMode modeAfter, string after, string words)
    {
        Assert.Equal(words, GateReach.Loosened(App(modeBefore, before, on: false), App(modeAfter, after, on: false), [], [])?.Words);
        // Also when the same save turns it off.
        Assert.StartsWith(words, GateReach.Loosened(App(modeBefore, before), App(modeAfter, after, on: false), [], [])?.Words, StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_taken_away_is_compared_with_the_gates_list_as_it_will_be()
    {
        var (own, none) = (App(GateMode.Lan, ""), App(GateMode.Lan, ""));
        own.LanCidrs = ["192.168.0.0/24"];
        System.Net.IPNetwork[] narrow = [System.Net.IPNetwork.Parse("192.168.0.0/24")], wide = [System.Net.IPNetwork.Parse("192.168.0.0/16")];

        Assert.NotNull(GateReach.Loosened(own, none, narrow, wide));
        Assert.Null(GateReach.Loosened(own, none, wide, narrow));
        Assert.NotNull(GateReach.Loosened(none, own, [], wide));
        // The gate's own list asks by itself.
        Assert.Null(GateReach.Loosened(none, App(GateMode.Lan, ""), narrow, wide));
    }

    [Theory]
    [InlineData(GateMode.Gate, "", GateMode.Open, "", "This lets anyone open app.example.com without signing in.")]
    [InlineData(GateMode.LanOnly, "", GateMode.Open, "", "This lets anyone open app.example.com without signing in.")]
    [InlineData(GateMode.Gate, "", GateMode.Gate, "/feed=Public", "This lets anyone open part of app.example.com without signing in.")]
    [InlineData(GateMode.Gate, "", GateMode.Lan, "", "This lets everyone on your home network open app.example.com without signing in.")]
    [InlineData(GateMode.Gate, "", GateMode.Gate, "/feed=LanOnly", "This lets everyone on your home network open part of app.example.com without signing in.")]
    [InlineData(GateMode.LanOnly, "", GateMode.Gate, "", "This lets people away from home reach app.example.com, or part of it, which only opened at home.")]
    [InlineData(GateMode.Gate, "/a=Public,/A/b=SignIn", GateMode.Gate, "/a=SignIn,/A/b=SignIn", "HomePort can't tell whether this lets somebody open part of app.example.com without signing in, because of how its paths are written.")]
    public void The_question_says_what_opens(GateMode modeBefore, string before, GateMode modeAfter, string after, string words) =>
        Assert.Equal(words, GateReach.Loosened(App(modeBefore, before), App(modeAfter, after), [], [])?.Words);

    [Fact]
    public void An_import_names_three_apps_and_counts_the_rest()
    {
        var opens = GateReach.Loosened(App(GateMode.Gate, ""), App(GateMode.Open, ""), [], [])!;

        Assert.Null(GateLoosened.All([]));
        Assert.Equal("This lets anyone open a.example.com without signing in. This lets anyone open b.example.com without signing in.",
            GateLoosened.All([opens with { App = "a.example.com" }, opens with { App = "b.example.com" }]));
        Assert.EndsWith("without signing in. One more app opens further too.", Many(4), StringComparison.Ordinal);
        Assert.EndsWith("without signing in. 2 more apps open further too.", Many(5), StringComparison.Ordinal);
        // One app in several steps of a plan is one app.
        Assert.Equal(opens.Words, GateLoosened.All([opens, opens, opens, opens]));

        string? Many(int count) => GateLoosened.All([.. Enumerable.Range(0, count).Select(i => opens with { App = $"app{i}.example.com" })]);
    }

    [Fact]
    public void The_box_adds_the_pages_own_words_when_they_are_about_something_else()
    {
        var access = new ConfirmAsk(ConfirmGroup.AppAccess, ConfirmNeed.Any);
        Assert.Equal("Page.", access.Words("Page."));
        Assert.Equal("It opens.", (access with { Why = "It opens." }).Words("Page."));
        Assert.Equal("It opens. Page.", (access with { Group = ConfirmGroup.Addresses, Why = "It opens." }).Words("Page."));
        Assert.Equal("It opens.", (access with { Group = ConfirmGroup.Addresses, Why = "It opens." }).Words(null));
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
            var modes = random.GetItems([GateMode.Gate, GateMode.Lan, GateMode.LanOnly, GateMode.Paths, GateMode.Open], 2);
            var mode = modes[0];
            // Some switch to another mode too.
            var (before, after) = (Any(mode, prefixes, random), Any(round % 3 == 0 ? modes[1] : mode, prefixes, random));
            var (then, now) = (Route(before), Route(after));
            var words = $"{mode}: {Words(before)} -> {after.Mode}: {Words(after)}";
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

        // Who gets in without signing in, and whether anyone away from home gets in at all, by the gate's own answer.
        static IEnumerable<string> Free(GateRoute route, string path)
        {
            var access = GatePathRules.Access(route, new PathString(path));
            return [.. ((string[])["home", "away"]).Where(from => !access.Refuses(from == "home") && !access.NeedsSignIn(from == "home")), .. access.Refuses(lan: false) ? (string[])[] : ["away, signed in"]];
        }
    }

    [Theory]
    // The rules decide: opened to anyone, only on the LAN, maybe, or nothing (and then nothing is written).
    [InlineData(GateMode.Gate, "/apiFeed=Public,/apifeed/admin=SignIn", "/apiFeed=Public", "public-paths: 1 path made public, open without signing in to HomePort: /apiFeed/admin")]
    [InlineData(GateMode.Gate, "/api=Public", "/Api=Public", "public-paths: 1 path made public, open without signing in to HomePort: /Api")]
    [InlineData(GateMode.Gate, "/api=Public,/Api/x=SignIn", "/api=Public", "public-paths: 1 path made public, open without signing in to HomePort: /api/x")]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=SignIn,/a/C/d=SignIn", "/a/b=Public,/A/c=Public,/a/C/d=Public", "public-paths: 2 paths made public, open without signing in to HomePort: /A/c, /a/C/d")]
    [InlineData(GateMode.Gate, "/feed=SignIn", "/feed=Public", "public-paths: 1 path made public, open without signing in to HomePort: /feed")]
    // On the LAN already, and now to anyone.
    [InlineData(GateMode.Lan, "/feed=LanOnly", "/feed=Public", "public-paths: 1 path made public, open without signing in to HomePort: /feed")]
    [InlineData(GateMode.Lan, "", "/feed=Public", "public-paths: 1 path made public, open without signing in to HomePort: /feed")]
    // Only on the LAN.
    [InlineData(GateMode.Lan, "/admin=SignIn", "", "lan-paths: 1 path now open on the LAN without signing in to HomePort: /admin")]
    [InlineData(GateMode.LanOnly, "/admin=SignIn", "/admin=Public", "lan-paths: 1 path now open on the LAN without signing in to HomePort: /admin")]
    [InlineData(GateMode.Gate, "", "/feed=LanOnly,/hook=Public", "public-paths: 1 path made public, open without signing in to HomePort: /hook; lan-paths: 1 path now open on the LAN without signing in to HomePort: /feed")]
    [InlineData(GateMode.Lan, "/admin=SignIn,/Admin/x=SignIn", "/Admin/x=SignIn", "lan-paths: 1 path now open on the LAN without signing in to HomePort: /admin")]
    // It can't be told, so it counts as the internet, also next to something that opens on the LAN.
    [InlineData(GateMode.Gate, "/A=Public,/a/b=SignIn", "/A=Public,/A/b=SignIn", "")]
    [InlineData(GateMode.Lan, "/A=Public,/a/b=SignIn,/z=SignIn", "/A=Public,/A/b=SignIn", "lan-paths: 1 path now open on the LAN without signing in to HomePort: /z")]
    // What opens for sure never hides what may have opened.
    [InlineData(GateMode.Open, "/A=SignIn,/a/b=SignIn,/A/b/c=Public", "/A=SignIn,/A/b/c=Public", "public-paths: 1 path made public, open without signing in to HomePort: /a/b/c; 1 path may now open without signing in to HomePort: /a/b")]
    [InlineData(GateMode.Lan, "/A=SignIn,/a/b=SignIn,/A/b/c=LanOnly", "/A=SignIn,/A/b/c=LanOnly", "lan-paths: 1 path now open on the LAN without signing in to HomePort: /a/b/c; 1 path may now open on the LAN without signing in to HomePort: /a/b")]
    // Mixed capitals that clearly open nothing: it asks, but nothing is written.
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public", "/a/b=Public", "")]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public", "/a/b=SignIn,/A/c=Public", "")]
    [InlineData(GateMode.Lan, "/a/b=Public", "/a/b=Public,/A/c=SignIn", "")]
    [InlineData(GateMode.Gate, "/a/b=Public,/A/c=Public,/admin=SignIn", "/a/b=Public,/A/c=Public", "")]
    [InlineData(GateMode.Open, "/a/b=SignIn,/A/c=SignIn", "/a/b=SignIn,/A/c=SignIn,/A/d=SignIn", "")]
    // A rule for the page it asks about itself, in any capitals, is a path like any other.
    [InlineData(GateMode.Open, "/homeport-check=SignIn", "", "public-paths: 1 path made public, open without signing in to HomePort: /homeport-check")]
    [InlineData(GateMode.Open, "/HomePort-Check=SignIn,/homeport-check-x=SignIn", "/homeport-check-x=SignIn", "public-paths: 1 path made public, open without signing in to HomePort: /HomePort-Check")]
    public void The_entry_says_what_the_question_was_about(GateMode mode, string before, string after, string entries)
    {
        var opening = Opening(App(mode, before), App(mode, after));

        Assert.NotNull(opening);
        Assert.Equal(entries, Words(opening));
    }

    [Theory]
    [InlineData("/", "")]
    [InlineData("/docs", "public-paths: 1 path made public, open without signing in to HomePort: /a")]
    public void A_protected_root_leaves_no_open_paths(string needsSignIn, string entries)
    {
        var opening = Opening(App(GateMode.Paths, "/a=SignIn,/A/b=SignIn", [needsSignIn]), App(GateMode.Paths, "/A/b=SignIn", [needsSignIn]));

        Assert.NotNull(opening);
        Assert.Equal(entries, Words(opening));
    }

    [Theory]
    // A new public rule under one that was public, next to one in new capitals.
    [InlineData(GateMode.Lan, "/api=Public,/share=Public", "/api=Public,/Share=Public,/api/v2=Public", "public-paths: 1 path made public, open without signing in to HomePort: /Share")]
    // The longest rule that stays decides, when it's written the same.
    [InlineData(GateMode.Gate, "/A=Public,/a/b=SignIn,/a/b/c=SignIn", "/A=Public,/a/b=SignIn", "")]
    [InlineData(GateMode.Open, "/A=SignIn,/a/b=SignIn,/a/b/c=SignIn", "/A=SignIn,/a/b=SignIn", "")]
    [InlineData(GateMode.Open, "/a=SignIn,/a/b=SignIn,/A/b/c=Public", "/a=SignIn,/A/b/c=Public", "")]
    // In other capitals it doesn't: /a/b/C/x had /a/b as written, and has nothing now.
    [InlineData(GateMode.Open, "/A=SignIn,/a/b=SignIn,/a/b/c=Public", "/A=SignIn,/a/b/c=Public", "public-paths: 1 path made public, open without signing in to HomePort: /a/b/C; 1 path may now open without signing in to HomePort: /a/b")]
    [InlineData(GateMode.Open, "/a=SignIn,/a/b=SignIn,/a/b/c=Public", "/a=SignIn,/a/b/c=Public", "")]
    public void A_rule_above_it_decides_what_a_change_further_down_opens(GateMode mode, string before, string after, string entries)
    {
        Assert.Equal(entries, Opening(App(mode, before), App(mode, after)) is { } opening ? Words(opening) : "");
    }

    [Theory]
    [InlineData("/two words")]
    [InlineData("/two\"words")]
    [InlineData("/two\"wo\"rds")]
    [InlineData("/\"")]
    [InlineData("/back\\slash")]
    [InlineData("/back\\\"both")]
    [InlineData("/a, /b")]
    [InlineData("/line\nbreak\r")]
    [InlineData("/a\"; 7 paths may now open without signing in to HomePort: /wrong")]
    [InlineData("/a; 7 paths may now open without signing in to HomePort: /wrong, \"")]
    [InlineData("/über and 2 more")]
    public void Any_path_reads_back_from_either_half_of_an_entry(string odd)
    {
        var app = App(GateMode.Gate, "");
        foreach (var (first, maybe) in new (string[], string[])[] { ([odd], ["/z"]), (["/z"], [odd]), ([odd, "/z", odd], [odd, odd]), ([odd], []), (["/1", odd, "/3", "/4"], ["/5", "/6", odd, "/8", "/9"]) })
        {
            foreach (var note in new[] { "", "; asked for by token 'x\"; 3 paths'" })
            {
                var detail = GateAdmin.PathsDetail(app, first, GateAdmin.MadePublic) + GateAdmin.AndMaybe(maybe, GateAdmin.MayOpen) + note;
                var read = GateAdmin.ReadPaths(detail);

                Assert.NotNull(read);
                Assert.Equal((first.Length, maybe.Length), (read.Value.First.Count, read.Value.Maybe?.Count ?? 0));
                Assert.Equal(first.Take(3), read.Value.First.Paths);
                Assert.Equal(maybe.Take(3), read.Value.Maybe?.Paths ?? []);
                Assert.DoesNotContain('\n', detail);
            }
        }

        // Cut short, or not its own words: it says so instead of reading less.
        var full = GateAdmin.PathsDetail(app, [odd], GateAdmin.MadePublic) + GateAdmin.AndMaybe([odd], GateAdmin.MayOpen);
        Assert.Null(GateAdmin.ReadPaths(full + "!"));
        Assert.Null(GateAdmin.ReadPaths(full[..^1]));
    }

    [Fact]
    public void A_dropped_path_it_cant_tell_of_may_have_opened()
    {
        const string rules = "/X=SignIn,/x/y=SignIn";

        Assert.Equal("maybe-public-paths: 1 path may now open without signing in to HomePort: /x/q",
            Words(Opening(App(GateMode.Paths, rules, ["/x/q", "/c"]), App(GateMode.Paths, rules, ["/c"]))!));
    }

    [Theory]
    // Still under /a, as the gate matches it: whole parts, in any capitals.
    [InlineData("/a", false)]
    [InlineData("/A", false)]
    [InlineData("/A/B", false)]
    [InlineData("/a/bc", true)]
    [InlineData("/a/b/c", true)]
    [InlineData("/other", true)]
    public void A_path_that_needed_sign_in_only_opens_when_no_other_one_covers_it(string stays, bool opens)
    {
        const string rules = "/X=SignIn,/x/y=SignIn";
        var opening = Opening(App(GateMode.Paths, rules, ["/a/b", stays]), App(GateMode.Paths, rules, [stays]));

        Assert.NotNull(opening);
        Assert.Equal(opens ? "public-paths: 1 path made public, open without signing in to HomePort: /a/b" : "", Words(opening));
    }

    [Fact]
    public void A_path_with_an_empty_part_doesnt_count_as_covered()
    {
        const string rules = "/X=SignIn,/x/y=SignIn";
        var opening = Opening(App(GateMode.Paths, rules, ["/a//b", "/c"]), App(GateMode.Paths, rules, ["/c"]));

        Assert.Contains("/a//b", Words(opening!), StringComparison.Ordinal);
    }

    [Theory]
    // A rule that answers as the app does changes nothing, also where capitals can't be compared.
    [InlineData("", "/über=App")]
    [InlineData("/über=App", "/über=App,/x=App")]
    [InlineData("/über=App,/x=App", "/über=App")]
    [InlineData("/über=App", "/über=App,/ÜBER/x=App")]
    public void A_rule_that_answers_as_the_app_does_opens_nothing(string before, string after)
    {
        var opening = Opening(App(GateMode.Paths, before, ["/docs"]), App(GateMode.Paths, after, ["/docs"]));

        Assert.NotNull(opening);
        Assert.Equal("", Words(opening));
    }

    [Fact]
    public void The_question_and_the_entries_agree_for_every_path()
    {
        string[] names = ["abc", "aBc", "Abc", "x\"y"];
        string[] paths = ["/", .. names.SelectMany(a => (string[])[$"/{a}", .. names.SelectMany(b => (string[])[$"/{a}/{b}", .. names.Select(c => $"/{a}/{b}/{c}")])])];
        string[] asked = [.. paths, .. paths.Select(path => path.TrimEnd('/') + "/other"), "/%", "/a//b"];
        var random = new Random(20261231);
        var (opens, maybe, lan, silent, quiet) = (0, 0, 0, 0, 0);
        for (var round = 0; round < 20000; round++)
        {
            var kept = names[random.Next(3)];
            string[] prefixes = round % 3 > 0 ? paths : [.. paths.Where(path => path.Split('/').All(part => part is "" or "x\"y" || part == kept))];
            var modes = random.GetItems([GateMode.Gate, GateMode.Lan, GateMode.LanOnly, GateMode.Paths, GateMode.Open], 2);
            var before = Any(modes[0], prefixes);
            // Often only one rule changes, as people do it.
            var after = random.Next(3) == 0 ? Any(random.Next(2) == 0 ? modes[0] : modes[1], prefixes) : OneChange(before);
            var (then, now) = (Route(before), Route(after));
            var words = $"{Written(before)} -> {Written(after)}";
            var reached = GateReach.Compare(before, after);
            // Also what it names itself, which can be in capitals none of the rules have.
            string[] ask = [.. asked, .. reached.Anyone.Concat(reached.Lan).Except(asked).SelectMany(path => new[] { path, path.TrimEnd('/') + "/other" })];
            var away = ask.Where(path => Free(now, path, lan: false) && !Free(then, path, lan: false)).ToList();
            var home = ask.Where(path => Free(now, path, lan: true) && !Free(then, path, lan: true)).ToList();

            var opening = Opening(before, after);
            var (made, may, onLan) = (Has(opening, GateAdmin.PublicAction) || Has(opening, GateAdmin.PublicPathsAction), Has(opening, GateAdmin.MaybePublicPathsAction), Has(opening, GateAdmin.LanPathsAction));
            words += $" ({(opening is null ? "no question" : Words(opening))}), away {string.Join(' ', away.Take(4))}, at home {string.Join(' ', home.Take(4))}";

            // Nothing is written without a question, and whatever opens to anyone is written.
            Assert.True(opening is null == !reached.Asks, words);
            Assert.True(opening is not null || (away.Count == 0 && home.Count == 0), words);
            Assert.True(away.Count == 0 || made || may, words);
            // "Made public" is only said of what the gate opens.
            Assert.True(!made || reached.Everything || reached.Anyone.All(path => IsNew(path, lan: false)), words);
            Assert.True(!made || away.Count > 0, words);
            Assert.True(!onLan || reached.Lan.All(path => IsNew(path, lan: true)), words);
            // With one spelling for each name there's no maybe.
            Assert.True(reached.Sure ? !may && made == (away.Count > 0) : reached.MayOpen.Count == 0 || opening is not null, words);
            // Saying that nothing may open has to be right, unless the whole app opens and the entry says that.
            Assert.True(reached.Sure || reached.Everything || ((away.Count == 0 || reached.MayOpen.Count > 0) && (home.Count == 0 || reached.MayOpenOnLan.Count > 0)), words);
            // Every path that opens is under one that's named, as open or as maybe open.
            if (!Has(opening, GateAdmin.PublicAction))
            {
                string[] named = [.. reached.Anyone.Concat(reached.MayOpen).Distinct(StringComparer.OrdinalIgnoreCase)];
                Assert.True(away.Where(path => path is not ("/%" or "/a//b")).All(path => GateRules.IsProtectedPath(path, named)), words);
                // And the alert reads every one of them from the entry, except what's only counted.
                string[] read = [.. (opening?.Entries ?? []).Where(entry => entry.Action != GateAdmin.LanPathsAction).SelectMany(entry =>
                    GateAdmin.ReadPaths(entry.Detail(after)) is var (first, second) ? [.. first.Paths, .. second?.Paths ?? []] : (string[])["unreadable"])];
                Assert.True(named.Length > 3 ? read.Length >= 3 : named.All(path => read.Contains(path, StringComparer.OrdinalIgnoreCase)), words);
            }

            string[] atHome = [.. reached.Anyone, .. reached.MayOpen, .. reached.Lan, .. reached.MayOpenOnLan];
            Assert.True(reached.Everything || home.Where(path => path is not ("/%" or "/a//b")).All(path => GateRules.IsProtectedPath(path, atHome)), words);

            // A LAN-only opening of a rule is written too.
            Assert.True(before.Mode != after.Mode || home.Count == 0 || made || may || onLan, words);
            _ = made ? opens++ : may ? maybe++ : onLan ? lan++ : opening is null ? quiet++ : silent++;

            bool IsNew(string path, bool lan) => new[] { path, path.TrimEnd('/') + "/other" }.Any(probe => Free(now, probe, lan) && !Free(then, probe, lan));
        }

        Assert.True(opens > 300 && maybe > 50 && lan > 300 && silent > 100 && quiet > 300, $"{opens} opened, {maybe} maybe, {lan} on the LAN, {silent} asked only, {quiet} not asked");

        GatedApp Any(GateMode mode, string[] prefixes) => App(mode,
            string.Join(',', random.GetItems(prefixes, random.Next(5)).DistinctBy(p => p.ToUpperInvariant()).Select(p => $"{p}={random.GetItems(Enum.GetValues<GatePathAccess>(), 1)[0]}")),
            mode == GateMode.Paths ? [.. random.GetItems(prefixes, random.Next(1, 3)).DistinctBy(p => p.ToUpperInvariant())] : []);

        GatedApp OneChange(GatedApp app)
        {
            List<GatePathRule> rules = [.. app.PathRules.Select(rule => new GatePathRule { Prefix = rule.Prefix, Access = rule.Access })];
            if (rules.Count > 0 && random.Next(2) == 0)
            {
                rules.RemoveAt(random.Next(rules.Count));
            }
            else if (rules.Count > 0)
            {
                rules[random.Next(rules.Count)].Access = random.GetItems(Enum.GetValues<GatePathAccess>(), 1)[0];
            }

            return App(app.Mode, string.Join(',', rules.Select(rule => $"{rule.Prefix}={rule.Access}")), [.. app.PathPrefixes]);
        }

        static string Written(GatedApp app) => $"{app.Mode} [{string.Join(' ', app.PathPrefixes)}] {string.Join(' ', app.PathRules.Select(r => $"{r.Prefix}={r.Access}"))}";

        static bool Free(GateRoute route, string path, bool lan) =>
            GatePathRules.Access(route, new PathString(path)) is var access && !access.Refuses(lan) && !access.NeedsSignIn(lan);

        static bool Has(GateOpening? opening, string action) => opening?.Entries.Any(entry => entry.Action == action) == true;
    }

    [Fact]
    public void Turning_on_an_app_that_is_open_says_so()
    {
        Assert.Equal(GateAdmin.PublicAction, Assert.Single(Opening(App(GateMode.Open, "", on: false), App(GateMode.Open, ""))!.Entries).Action);
        Assert.Equal(GateAdmin.PublicPathsAction, Assert.Single(Opening(App(GateMode.Gate, "/feed=Public", on: false), App(GateMode.Gate, "/feed=Public"))!.Entries).Action);
        // The save's own entry says it's on and who gets in at home.
        Assert.Empty(Opening(App(GateMode.Lan, "", on: false), App(GateMode.Lan, ""))!.Entries);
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

    private static string Words(GateOpening opening) =>
        string.Join("; ", opening.Entries.Select(entry => $"{entry.Action["gate.app.".Length..]}: {entry.Detail(App(GateMode.Gate, ""))["Gated app 1 'app.example.com': ".Length..]}"));

    private static bool Asks(GatedApp before, GatedApp after) => Saved(before, after, (db, app) => GateAdmin.Asks(db, app, GateAdmin.Loosened(db, app, [], [])).Contains(ConfirmGroup.AppAccess));

    // With networks of its own, where the gate's list is 192.168.0.0/23.
    private static bool Asks(GatedApp before, GatedApp after, string[] lanBefore, string[] lanAfter)
    {
        (before.LanCidrs, after.LanCidrs) = ([.. lanBefore], [.. lanAfter]);
        System.Net.IPNetwork[] gate = [System.Net.IPNetwork.Parse("192.168.0.0/23")];
        return GateReach.Loosened(before, after, gate, gate) is not null;
    }

    private static string[] List(string networks) => networks.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static GateOpening? Opening(GatedApp before, GatedApp after) => Saved(before, after, GateAdmin.Opening);

    private static T Saved<T>(GatedApp before, GatedApp after, Func<HomePortDb, GatedApp, T> read)
    {
        // A copy, so the apps can be used again.
        before = App(before.Mode, string.Join(',', before.PathRules.Select(rule => $"{rule.Prefix}={rule.Access}")), [.. before.PathPrefixes], before.Enabled);
        using var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>().UseSqlite("Data Source=:memory:").Options);
        db.Attach(before);
        (before.Enabled, before.Mode, before.PathPrefixes, before.PathRules) = (after.Enabled, after.Mode, after.PathPrefixes, after.PathRules);
        db.ChangeTracker.DetectChanges();
        return read(db, before);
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
