using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>Apps in every mode, with allow lists and path rules, behind a real gate; and people in several groups.</summary>
public sealed class GateSummaryFixture : IAsyncLifetime
{
    public const string Lan = "192.168.0.0/24";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>Who asks: nobody signed in, then people by group (friend is a Guest on two apps' user lists).</summary>
    public List<(string Name, int? UserId, int GroupId, string? Cookie)> Callers { get; } = [];

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com"), (SharedCookie.Setting, SharedCookie.Domain)] };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Callers.Add(("nobody", null, GroupLevels.Guest, null));
        foreach (var (name, group) in new[] { ("admin", GroupLevels.Admin), ("coadmin", GroupLevels.CoAdmin), ("power", GroupLevels.PowerUser), ("user", GroupLevels.User), ("friend", GroupLevels.Guest) })
        {
            var user = await Factory.AddUserAsync("summary-" + name, group);
            using var response = await Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative));
            response.EnsureSuccessStatusCode();
            var cookie = SigninFixture.OverHttps(SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(HomePort.Web.Auth.AuthSetup.CookieName + "=", StringComparison.Ordinal)));
            Callers.Add((name, user.Id, group, cookie));
        }

        var friend = Callers.Single(c => c.Name == "friend").UserId!.Value;
        await Factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = [Lan] });
            db.GatedApps.AddRange(
                new GatedApp
                {
                    Host = "vault.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Lan, MinGroupId = GroupLevels.User,
                    AllowedUserIds = [friend],
                    PathRules =
                    [
                        new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin },
                        new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public },
                        new GatePathRule { Prefix = "/api/internal", Access = GatePathAccess.LanOnly },
                        new GatePathRule { Prefix = "/docs", Access = GatePathAccess.SignIn },
                    ],
                },
                new GatedApp
                {
                    Host = "solver.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.LanOnly,
                    PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.CoAdmin }],
                },
                new GatedApp
                {
                    Host = "wiki.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, MinGroupId = GroupLevels.PowerUser,
                    AllowedGroupIds = [GroupLevels.User], PathPrefixes = ["/edit", "/Settings"],
                    PathRules = [new GatePathRule { Prefix = "/settings/help", Access = GatePathAccess.Public }],
                },
                new GatedApp { Host = "strict.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, AllowedUserIds = [friend], AllowedGroupIds = [GroupLevels.User] },
                new GatedApp
                {
                    Host = "anyone.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.AnySignedIn,
                    PathRules = [new GatePathRule { Prefix = "/lan", Access = GatePathAccess.LanOnly }, new GatePathRule { Prefix = "/open", Access = GatePathAccess.Public }],
                },
                new GatedApp
                {
                    Host = "guests.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.AnySignedIn,
                    AllowedGroupIds = [GroupLevels.Guest],
                },
                // Two paths that differ only in case and get different answers: paths mode protects /Admin in any case,
                // while the public rule matches /admin exactly (and /Admin gets both answers at once, the stricter one).
                new GatedApp
                {
                    Host = "cased.example.com", BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, MinGroupId = GroupLevels.User,
                    PathPrefixes = ["/Admin"], PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.Public }],
                });
            await db.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

/// <summary>
/// The "who gets in" summary on Admin > Gate is checked against what the gate really does: every path it names (and one
/// under it), from the LAN and from outside, for people in several groups and on the allow lists.
/// </summary>
public sealed class GateSummaryTests(GateSummaryFixture fixture) : IClassFixture<GateSummaryFixture>
{
    private const string Proxy = "127.0.0.1";
    private const string LanClient = "192.168.0.10";
    private const string Outside = "203.0.113.6";

    private static readonly IReadOnlyList<(int Id, string Name)> Groups =
        [(0, "Admin"), (1, "Co-Admin"), (2, "Super User"), (3, "Power User"), (4, "User"), (999, "Guest")];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("vault.example.com")]
    [InlineData("solver.example.com")]
    [InlineData("wiki.example.com")]
    [InlineData("strict.example.com")]
    [InlineData("anyone.example.com")]
    [InlineData("guests.example.com")]
    [InlineData("cased.example.com")]
    public async Task Every_part_of_the_summary_matches_what_the_gate_decides(string host)
    {
        var (app, summary) = await SummaryAsync(host);
        var mismatches = new List<string>();

        foreach (var part in summary.Parts)
        {
            foreach (var path in (part.Paths.Count == 0 ? ["/"] : part.Paths).SelectMany(path => new[] { path, path.TrimEnd('/') + "/deeper" }))
            {
                foreach (var (client, who) in new[] { (LanClient, part.Lan), (Outside, part.Elsewhere) })
                {
                    foreach (var caller in fixture.Callers)
                    {
                        var expected = Expected(who, app, caller.UserId, caller.GroupId);
                        using var response = await SendAsync(host, path, caller.Cookie, client);
                        if (response.StatusCode != expected)
                        {
                            mismatches.Add($"{path} from {client} as {caller.Name}: summary says {expected}, gate says {response.StatusCode}");
                        }
                    }
                }
            }
        }

        Assert.Empty(mismatches);
    }

    [Theory]
    [InlineData("vault.example.com",
        "On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: Admin → User, plus summary-friend, signed in · " +
        "/admin: Admins only, signed in, even on your LAN · /api: anyone, no sign-in · " +
        "/api/internal: on your LAN anyone, no sign-in; elsewhere refused, even signed in · /docs: Admin → User, plus summary-friend, signed in, even on your LAN · " +
        "/api in another letter case (/API): on your LAN anyone, no sign-in; elsewhere Admin → User, plus summary-friend, signed in · " +
        "Paths with %-escapes, \\, ;, // or a part ending in a dot: on your LAN Admins only, signed in; elsewhere refused, even signed in")]
    [InlineData("solver.example.com",
        "On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: refused, even signed in · " +
        "/admin: on your LAN Admin → Co-Admin, signed in; elsewhere refused, even signed in · " +
        "Paths with %-escapes, \\, ;, // or a part ending in a dot: on your LAN Admin → Co-Admin, signed in; elsewhere refused, even signed in")]
    [InlineData("wiki.example.com",
        "Everywhere: anyone, no sign-in · /edit, /Settings: Admin → Power User, plus the User group, signed in · /settings/help: anyone, no sign-in · " +
        "/settings/help in another letter case (/SETTINGS/HELP): Admin → Power User, plus the User group, signed in · " +
        "Paths with %-escapes, \\, ;, // or a part ending in a dot: Admin → Power User, plus the User group, signed in")]
    [InlineData("strict.example.com", "Everywhere: Admins, plus summary-friend and the User group, signed in")]
    [InlineData("anyone.example.com",
        "Everywhere: any signed-in user except the Guest group · /lan: on your LAN anyone, no sign-in; elsewhere refused, even signed in · /open: anyone, no sign-in · " +
        "/lan in another letter case (/LAN): on your LAN any signed-in user except the Guest group; elsewhere refused, even signed in · " +
        "/open in another letter case (/OPEN): any signed-in user except the Guest group · " +
        "Paths with %-escapes, \\, ;, // or a part ending in a dot: on your LAN any signed-in user except the Guest group; elsewhere refused, even signed in")]
    [InlineData("guests.example.com", "Everywhere: any signed-in user, the Guest group included")]
    [InlineData("cased.example.com", "Everywhere: anyone, no sign-in · /Admin: Admin → User, signed in · /admin: anyone, no sign-in · " +
        "/admin in another letter case (/ADMIN): Admin → User, signed in · Paths with %-escapes, \\, ;, // or a part ending in a dot: Admin → User, signed in")]
    public async Task The_summary_reads_as_one_answer(string host, string text)
    {
        var (_, summary) = await SummaryAsync(host);

        Assert.Equal(text, summary.Text);
    }

    [Theory]
    [InlineData("anyone.example.com", "except the Guest group", HttpStatusCode.Forbidden)]
    [InlineData("guests.example.com", "the Guest group included", HttpStatusCode.OK)]
    public async Task Anyone_signed_in_says_whether_guests_get_in_as_the_gate_decides(string host, string words, HttpStatusCode guest)
    {
        var (_, summary) = await SummaryAsync(host);
        var friend = fixture.Callers.Single(c => c.Name == "friend");
        var user = fixture.Callers.Single(c => c.Name == "user");

        using var asGuest = await SendAsync(host, "/", friend.Cookie, Outside);
        using var asUser = await SendAsync(host, "/", user.Cookie, Outside);

        Assert.Equal(GroupLevels.Guest, friend.GroupId);
        Assert.Contains(words, summary.Lines[0].Text, StringComparison.Ordinal);
        Assert.Equal(guest, asGuest.StatusCode);
        Assert.Equal(HttpStatusCode.OK, asUser.StatusCode);
    }

    [Theory]
    [InlineData(GateMode.Gate, "User")]
    [InlineData(GateMode.Lan, "User, from outside")]
    [InlineData(GateMode.Paths, "User, on those paths")]
    [InlineData(GateMode.LanOnly, "Anyone at home")]
    [InlineData(GateMode.Open, "Anyone")]
    public void The_table_names_a_group_only_where_a_sign_in_decides(GateMode mode, string who) =>
        Assert.Equal(who, GateSummary.WhoText(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.0.2.1/", Mode = mode, MinGroupId = GroupLevels.User }, new GateNames(Groups, new Dictionary<int, string>())));

    [Theory]
    [InlineData(GateMode.Gate, new[] { 7 }, new int[0], "Admin and bob")]
    [InlineData(GateMode.Gate, new int[0], new[] { GroupLevels.Guest }, "Admin and the Guest group")]
    [InlineData(GateMode.Gate, new[] { 7, 8 }, new[] { GroupLevels.Guest }, "Admin and 3 more")]
    [InlineData(GateMode.Lan, new[] { 7 }, new int[0], "Admin and bob, from outside")]
    [InlineData(GateMode.Paths, new[] { 7, 8 }, new int[0], "Admin and 2 more, on those paths")]
    [InlineData(GateMode.LanOnly, new[] { 7 }, new int[0], "Anyone at home")]
    // Someone deleted since, and the group that gets in anyway, add nobody.
    [InlineData(GateMode.Gate, new[] { 99 }, new[] { GroupLevels.Admin }, "Admin")]
    public void The_table_counts_who_the_allow_lists_add(GateMode mode, int[] users, int[] groups, string who)
    {
        var app = new GatedApp { Host = "app.example.com", BackendUrl = "http://192.0.2.1/", Mode = mode, MinGroupId = GroupLevels.Admin, AllowedUserIds = [.. users], AllowedGroupIds = [.. groups] };
        var names = new GateNames(Groups, new Dictionary<int, string> { [7] = "bob", [8] = "alice" });

        Assert.Equal(who, GateSummary.WhoText(app, names));
        if (users.Contains(8) && groups.Length > 0)
        {
            Assert.Equal(["alice", "bob", "the Guest group"], GateSummary.AllowedToo(app, names));
        }
    }

    [Theory]
    [InlineData(new int[0], "Admin and 3 more", null)]
    [InlineData(new[] { 7 }, "Admin and 2 more", "bob is blocked")]
    [InlineData(new[] { 7, 8 }, "Admin and carol", "alice and bob are blocked")]
    [InlineData(new[] { 7, 8, 9 }, "Admin", "alice, bob and carol are blocked")]
    // Blocked, but not on this app's list.
    [InlineData(new[] { 10 }, "Admin and 3 more", null)]
    public void Somebody_blocked_isnt_listed_as_getting_in(int[] blocked, string who, string? note)
    {
        var app = new GatedApp { Host = "app.example.com", BackendUrl = "http://192.0.2.1/", MinGroupId = GroupLevels.Admin, AllowedUserIds = [7, 8, 9] };
        var names = new GateNames(Groups, new Dictionary<int, string> { [7] = "bob", [8] = "alice", [9] = "carol", [10] = "dave" }) { Blocked = blocked.ToHashSet() };

        Assert.Equal(who, GateSummary.WhoText(app, names));
        Assert.Equal(note, GateSummary.BlockedText(app, names));
        Assert.Equal(!blocked.Contains(7), GateSummary.For(app, [], names).Text.Contains("bob", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_gate_page_leaves_out_whoever_cant_sign_in(bool disabled, bool locked)
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("ann", GroupLevels.Admin);
        var bob = await factory.AddUserAsync("bob", GroupLevels.User);
        await factory.UpdateAsync(async db =>
        {
            var user = await db.Users.FindAsync([bob.Id], TestContext.Current.CancellationToken);
            (user!.Disabled, user.Locked) = (disabled, locked);
            db.GatedApps.Add(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.0.2.1/", MinGroupId = GroupLevels.Admin, AllowedUserIds = [bob.Id] });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        using var client = await factory.SignedInClientAsync(admin);

        var html = await client.GetStringAsync(new Uri("/admin/gate", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Contains("app.example.com", html, StringComparison.Ordinal);
        Assert.Equal(!disabled && !locked, html.Contains("Admin and bob", StringComparison.Ordinal));
    }

    [Fact]
    public void The_form_summary_follows_unsaved_fields_and_says_what_it_leaves_out()
    {
        var names = new GateNames(Groups, new Dictionary<int, string> { [7] = "dave", [8] = "erin", [9] = "bob", [10] = "carol", [11] = "zed" });
        var form = new GateAppForm
        {
            Mode = GateMode.Lan,
            MinGroupId = GroupLevels.User,
            AllowedUserIds = [7, 8, 9, 10, 11],
            AllowedGroupIds = [GroupLevels.PowerUser, GroupLevels.Guest],
            PathRules =
            [
                new GatePathRule { Prefix = "/a", Access = GatePathAccess.Public },
                new GatePathRule { Prefix = "/b/", Access = GatePathAccess.Public },
                new GatePathRule { Prefix = string.Empty, Access = GatePathAccess.SignIn },
            ],
        };

        var withoutLan = GateSummary.ForForm(form, [], names);
        form.LanCidrs = "10.0.0.0/8";
        var withLan = GateSummary.ForForm(form, [], names);

        Assert.Equal(
            "Everywhere: Admin → User, plus bob, carol, dave, 2 more and the Guest group, signed in (no LAN networks are set, so nobody counts as on your LAN) · " +
            "/a, /b: anyone, no sign-in · /a in another letter case (/A): Admin → User, plus bob, carol, dave, 2 more and the Guest group, signed in · /b in another letter case (/B): Admin → User, plus bob, carol, dave, 2 more and the Guest group, signed in · " +
            "Paths with %-escapes, \\, ;, // or a part ending in a dot: Admin → User, plus bob, carol, dave, 2 more and the Guest group, signed in · Not counted yet: a path rule that isn't finished",
            withoutLan.Text);
        Assert.StartsWith("On your LAN (10.0.0.0/8): anyone, no sign-in · Elsewhere: Admin → User", withLan.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mixed_case_is_warned_about_when_both_cases_have_rules()
    {
        var app = new GatedApp
        {
            Host = "x.example.com",
            BackendUrl = "http://192.0.2.1/",
            MinGroupId = GroupLevels.User,
            PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.Public }, new GatePathRule { Prefix = "/ADMIN", Access = GatePathAccess.SignIn }],
        };

        var summary = GateSummary.For(app, [], new GateNames(Groups, new Dictionary<int, string>()));

        Assert.Contains("/admin in another letter case (/Admin): ", summary.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(GateMode.Gate, "Everyone signs in")]
    [InlineData(GateMode.Lan, "No sign-in at home, sign-in from outside · 2 path rules")]
    [InlineData(GateMode.LanOnly, "Only from home, no sign-in · 2 path rules")]
    [InlineData(GateMode.Paths, "Sign-in only on some paths · 2 path rules")]
    public void The_table_names_modes_in_words(GateMode mode, string text)
    {
        List<GatePathRule> rules = mode == GateMode.Gate ? [] : [new() { Prefix = "/a" }, new() { Prefix = "/b" }];

        Assert.Equal(text, GateSummary.ModeText(new GatedApp { Host = "x.example.com", BackendUrl = "http://192.0.2.1/", Mode = mode, PathRules = rules }));
    }

    // What the gate answers a JSON request: refused off the LAN, 401 to someone not signed in, 403 to someone not allowed.
    private static HttpStatusCode Expected(GateWho who, GatedApp app, int? userId, int groupId) => who.Verdict switch
    {
        GateVerdict.Refused => HttpStatusCode.Forbidden,
        GateVerdict.Anyone => HttpStatusCode.OK,
        _ when userId is null => HttpStatusCode.Unauthorized,
        _ => groupId <= who.MinGroupId || (who.UseAllowLists && (app.AllowedUserIds.Contains(userId.Value) || app.AllowedGroupIds.Contains(groupId)))
            ? HttpStatusCode.OK
            : HttpStatusCode.Forbidden,
    };

    private async Task<(GatedApp App, GateSummary Summary)> SummaryAsync(string host)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var app = await db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == host, Cancel);
        var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Username, Cancel);
        var lan = GateRules.ParseNetworks([GateSummaryFixture.Lan]).Networks;
        return (app, GateSummary.For(app, lan, new GateNames(Groups, users)));
    }

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie, string clientIp)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost" + path));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, Proxy);
        request.Headers.Add("X-Forwarded-For", clientIp);
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }
}
