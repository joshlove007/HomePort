using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Audit;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The users table's menu, the audit log in words, and times in words.</summary>
public sealed class AdminAccessPagesTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminAccessPagesTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly UserMenuFacts Everything = new("bob", IsSelf: false, CanManage: true, CanSignOut: true, CallerIsAdmin: true,
        HasPassword: true, HasTwoFactor: true, CanLinkDirectory: true, HasSsoLinks: true, CanMakeLocal: true, Locked: true, Blocked: true);

    [Fact]
    public void Every_action_that_ends_sessions_weakens_sign_in_or_deletes_asks_first()
    {
        var items = UserMenu.For(Everything).ToDictionary(i => i.Action);

        Assert.Equal(Enum.GetValues<UserAction>().Order(), items.Keys.Order());
        foreach (var action in new[] { UserAction.Unlock, UserAction.Unblock, UserAction.SignOutEverywhere, UserAction.ResetTwoFactor, UserAction.LinkDirectory, UserAction.MakeLocal, UserAction.RemoveSsoLinks, UserAction.Delete })
        {
            Assert.NotNull(items[action].Confirm);
            Assert.Contains("bob", items[action].Confirm!.Message, StringComparison.Ordinal);
        }

        // For an Admin's or Co-Admin's sign-in, the question is in the dialog that also confirms who's asking.
        var admin = UserMenu.For(Everything with { IsAdmin = true }).ToDictionary(i => i.Action);
        foreach (var action in new[] { UserAction.ResetTwoFactor, UserAction.LinkDirectory, UserAction.MakeLocal, UserAction.RemoveSsoLinks })
        {
            Assert.Null(admin[action].Confirm);
        }
    }

    [Fact]
    public void HomePorts_own_lock_and_block_have_a_way_out_that_says_whose_they_are()
    {
        static string[] Labels(UserMenuFacts facts) => [.. UserMenu.For(facts).Where(i => i.Action is UserAction.Unlock or UserAction.Unblock).Select(i => i.Label)];

        Assert.Equal(["Unlock…", "Enable…"], Labels(Everything));
        Assert.Equal(["Unlock in HomePort…", "Enable in HomePort…"], Labels(Everything with { FollowsShip = true }));
        Assert.Empty(Labels(Everything with { Locked = false, Blocked = false }));
        Assert.Empty(Labels(Everything with { IsSelf = true }));
        Assert.Empty(Labels(Everything with { CanManage = false }));
    }

    [Fact]
    public void What_happens_to_sessions_and_tokens_is_said_first_and_tokens_only_when_there_are_any()
    {
        Assert.Equal("Signs them out everywhere.", AccountEffects.Lock(0));
        Assert.Equal("Signs them out everywhere. Their API token is paused until they're unlocked.", AccountEffects.Lock(1));
        Assert.Equal("Signs them out everywhere.", AccountEffects.Disable(0));
        Assert.Equal("Signs them out everywhere and revokes their 2 API tokens for good, even if you enable them again.", AccountEffects.Disable(2));

        static IReadOnlyList<string> Points(int tokens) => UserMenu.For(Everything with { TokensEnablingRevokes = tokens }).Single(i => i.Action == UserAction.Unblock).Confirm!.Points;
        Assert.Empty(Points(0));
        Assert.Equal(["Enabling them revokes their API token for good."], Points(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HomePorts_dialog_says_that_the_lock_is_ships(bool mayUnlock)
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new Microsoft.AspNetCore.Components.Web.HtmlRenderer(provider, provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        var unlock = mayUnlock ? new HomePort.Web.Dock.ShipLink("/tab/SHIP?at=%2Fadmin%2Fusers%2F1", false) : null;
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<ShipLockNote>(
            Microsoft.AspNetCore.Components.ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ShipLockNote.Unlock)] = unlock }))).ToHtmlString());

        Assert.Contains("Locked in SHIP", html, StringComparison.Ordinal);
        // In a window of its own: the dialog may hold changes.
        Assert.Equal(mayUnlock, html.Contains("target=\"_blank\"", StringComparison.Ordinal));
        Assert.Equal(mayUnlock, html.Contains("href=\"/tab/SHIP?at=", StringComparison.Ordinal));
        Assert.Equal(!mayUnlock, html.Contains("Somebody with admin rights in SHIP", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_confirmed_action_runs_and_a_cancelled_one_does_not()
    {
        var delete = UserMenu.For(Everything).Single(i => i.Action == UserAction.Delete);
        var sessions = UserMenu.For(Everything).Single(i => i.Action == UserAction.Sessions);
        var asked = new List<string>();
        var ran = 0;

        Assert.False(await UserMenu.RunAsync(delete, q => { asked.Add(q.Title); return Task.FromResult(false); }, () => { ran++; return Task.CompletedTask; }));
        Assert.Equal(0, ran);
        Assert.True(await UserMenu.RunAsync(delete, q => { asked.Add(q.Title); return Task.FromResult(true); }, () => { ran++; return Task.CompletedTask; }));
        Assert.Equal(1, ran);
        Assert.True(await UserMenu.RunAsync(sessions, _ => throw new InvalidOperationException("Sessions only opens a page"), () => { ran++; return Task.CompletedTask; }));
        Assert.Equal(["Delete user", "Delete user"], asked);
    }

    [Fact]
    public void Nobody_is_offered_deleting_themselves_or_what_their_group_may_not_do()
    {
        var self = UserMenu.For(Everything with { IsSelf = true }).Select(i => i.Action);
        var coAdminOnAdmin = UserMenu.For(Everything with { CanManage = false, CanSignOut = false, CallerIsAdmin = false }).Select(i => i.Action);

        Assert.DoesNotContain(UserAction.Delete, self);
        Assert.Equal([UserAction.Sessions], coAdminOnAdmin);
    }

    [Fact]
    public void No_password_pill_while_sign_in_checks_the_directory_only()
    {
        var user = new User { Username = "pw", PasswordHash = "x", Created = DateTime.UtcNow };
        var names = new Dictionary<string, string>();

        Assert.Equal(["Password"], UserSignInMethods.For(user, [], names).Select(m => m.Label));
        Assert.Empty(UserSignInMethods.For(user, [], names, directoryOnly: true));
    }

    [Theory]
    [InlineData("homepage.update", "Changed homepage widget")]
    [InlineData("signin.ok", "Signed in")]
    [InlineData("user.2fa.reset", "Reset two-factor sign-in")]
    [InlineData("homepage.jellyfin.update", "Changed Jellyfin widget")]
    [InlineData("homepage.request.deny", "Declined a media request")]
    [InlineData("tab.archive", "Tabs: archive")]
    [InlineData("widget.made-up", "Made up")]
    [InlineData("gate.import", "Imported gate rules")]
    public void Action_keys_read_as_phrases(string action, string phrase) => Assert.Equal(phrase, AuditText.Describe(action));

    [Theory]
    [InlineData("homepage.update", "Homepage widget 'plex': enabled True, group 4", "Homepage widget 'plex': turned on, visible to User and up")]
    [InlineData("config.update", "Bookmarks plugin: enabled False", "Bookmarks plugin: turned off")]
    [InlineData("homepage.update", "Homepage widget 'calendar': enabled True, group 998", "Homepage widget 'calendar': turned on, visible to anyone signed in")]
    [InlineData("homepage.update", "Homepage widget 'x': enabled False, group 42", "Homepage widget 'x': turned off, visible to a group that no longer exists")]
    [InlineData("user.update", "User 5 'bob': email, group", "User 'bob': email, group")]
    [InlineData("user.update", "User 5 'bob': email, group 4 to 0", "User 'bob': email, group: User → Admin")]
    [InlineData("user.update", "User 5 'bob': group_id", "User 'bob': group")]
    [InlineData("tab.update", "Tab 5 'Plex': group_id, group_id_max", "Tab 'Plex': who sees it")]
    [InlineData("bookmark-category.delete", "Bookmark category 12 'Media'", "Bookmark category 'Media'")]
    [InlineData("signin.ok", "method=local ip=192.0.2.7", "Password · from 192.0.2.7")]
    [InlineData("signin.ok", "method=local ip=::1", "Password · this computer")]
    [InlineData("signin.failed", "ip=127.0.0.1", "this computer")]
    [InlineData("signin.ok", "method=oidc:entra ip=192.0.2.7", "Microsoft · from 192.0.2.7")]
    [InlineData("signin.failed", "ip=198.51.100.9", "from 198.51.100.9")]
    [InlineData("signin.oidc", "Signed in with entra", "Microsoft")]
    [InlineData("gate.import", "Imported gate rules: 3 added, 0 updated, 0 unchanged, LAN networks replaced", "3 apps added, LAN networks replaced")]
    [InlineData("gate.import", "Imported gate rules: 0 added, 1 updated, 2 unchanged", "1 app updated, 2 unchanged")]
    [InlineData("gate.import", "Imported gate rules: 0 added, 0 updated, 0 unchanged", "nothing changed")]
    // A gated app's fields in the words its editor uses; a tab's name after them stays as written.
    [InlineData("gate.app.update", "Gated app 3 'tv.example.com': BarStyle (Pill -> TopBar), HostOnlyCookie, MinGroupId (for tab \"Mode, Enabled\")",
        "Gated app 'tv.example.com': HomePort bar: Pill → Top bar, Use a cookie of this host only, Who gets in (for tab \"Mode, Enabled\")")]
    [InlineData("gate.app.update", "Gated app 3 'tv.example.com': Mode (Gate -> Open), ActivityTimeoutSeconds",
        "Gated app 'tv.example.com': Sign-in: Everyone signs in → Anyone on the internet, no sign-in, Idle timeout")]
    // An app made for a tab is named by its host and the tab, never its id; the tab's name stays as written.
    [InlineData("gate.app.create", "Gated app 3 'tv.example.com' (for tab \"True group 4\")", "Gated app 'tv.example.com' (for tab \"True group 4\")")]
    [InlineData("gate.app.update", "Gated app 3 'tv.example.com': MinGroupId (for tab \"User 7 'bob': group 4\")",
        "Gated app 'tv.example.com': Who gets in (for tab \"User 7 'bob': group 4\")")]
    [InlineData("gate.app.trust", "Gated app 7 'portal.example.com/jelly' (for tab \"Bob's \"TV\")\"): trusted with HomePort sessions (path mode, shares HomePort's origin)",
        "Gated app 'portal.example.com/jelly' (for tab \"Bob's \"TV\")\"): trusted with HomePort sessions (path mode, shares HomePort's origin)")]
    [InlineData("gate.app.public", "Gated app 3 'tv.example.com': anyone who finds it can reach it without signing in to HomePort",
        "Gated app 'tv.example.com': anyone who finds it can reach it without signing in to HomePort")]
    [InlineData("gate.app.public-paths", "Gated app 3 'tv.example.com': 2 paths made public, open without signing in to HomePort: /api/True, /share",
        "Gated app 'tv.example.com': 2 paths made public, open without signing in to HomePort: /api/True, /share")]
    // Only the header's id goes: a path that reads like another gated app keeps its number.
    [InlineData("gate.app.public-paths", "Gated app 3 'tv.example.com': 1 path made public, open without signing in to HomePort: \"/Gated app 12 'demo':status\"",
        "Gated app 'tv.example.com': 1 path made public, open without signing in to HomePort: \"/Gated app 12 'demo':status\"")]
    [InlineData("homepage.update", "Homepage widget 'x': enabled True, group ３", "Homepage widget 'x': turned on, group ３")]
    [InlineData("homepage.update", "Homepage widget 'x': enabled True, group 99999999999", "Homepage widget 'x': turned on, group 99999999999")]
    [InlineData("tab.update", "Tab 3 'True group 4': enabled False", "Tab 'True group 4': turned off")]
    [InlineData("tab.update", "Tab 3 'Bob's group 4': enabled False", "Tab 'Bob's group 4': turned off")]
    [InlineData("homepage.update", "Homepage widget 'Bob's True app': enabled True, group 4", "Homepage widget 'Bob's True app': turned on, visible to User and up")]
    // A new account's entry ends in the group it starts in; the name before it stays as written.
    [InlineData("user.create", "User 5 'True group 4'; in group 4", "User 'True group 4'; in the User group")]
    [InlineData("user.create", "User 5 'bob': email; in group 0", "User 'bob': email; in the Admin group")]
    [InlineData("user.create", "User 5 'x'; in group 0'; in group 4", "User 'x'; in group 0'; in the User group")]
    [InlineData("invite.redeem", "User 7 'True group 4' created with invite 3 (1 of 5 used); in group 4; ip=192.0.2.7",
        "User 'True group 4' created with invite 3 (1 of 5 used); in the User group; from 192.0.2.7")]
    // Only the whole invite metadata at the end closes a name; the same words inside one don't.
    [InlineData("user.update", "User 5 'x' created with invite 3 (True group 4)': email", "User 'x' created with invite 3 (True group 4)': email")]
    [InlineData("invite.redeem", "User 5 'x' created with invite 3 (True group 4)' created with invite 3 (1 of 5 used); in group 4; ip=192.0.2.7",
        "User 'x' created with invite 3 (True group 4)' created with invite 3 (1 of 5 used); in the User group; from 192.0.2.7")]
    [InlineData("invite.redeem", "User 7 'kid' created with invite 3 (1 of 1 used); ip=192.0.2.7", "User 'kid' created with invite 3 (1 of 1 used); from 192.0.2.7")]
    // A name that ends like the invite metadata: the "ip=" suffix stops before the apostrophe that closes the name.
    [InlineData("user.create", "User 5 'x' created with invite 1 (1 of 1 used); ip=True'", "User 'x' created with invite 1 (1 of 1 used); ip=True'")]
    [InlineData("homepage.update", "Homepage widget 'x' created with invite 1 (1 of 1 used); ip=True'", "Homepage widget 'x' created with invite 1 (1 of 1 used); ip=True'")]
    [InlineData("invite.redeem", "User 7 'x' created with invite 1 (1 of 1 used); ip=True' created with invite 3 (1 of 1 used); ip=192.0.2.7",
        "User 'x' created with invite 1 (1 of 1 used); ip=True' created with invite 3 (1 of 1 used); from 192.0.2.7")]
    // An account's group is one group, not a threshold.
    [InlineData("oidc.lastAdminKept",
        "Microsoft's group mapping says group 4, but this is the last active Admin, so they stay Admin. Make another account Admin or map their Microsoft group to 0.",
        "Microsoft's group mapping says the User group, but this is the last active Admin, so they stay Admin. Make another account Admin or map their Microsoft group to the Admin group.")]
    [InlineData("oidc.lastAdminKept", "Synology's group mapping says group 42, but", "Synology's group mapping says a group that no longer exists, but")]
    public void Details_read_without_ids_booleans_or_group_numbers(string action, string detail, string words) =>
        Assert.Equal(words, AuditText.Detail(action, detail, new Dictionary<int, string> { [GroupLevels.Admin] = "Admin", [GroupLevels.User] = "User" }));

    [Theory]
    [InlineData("tab.update", "bob", "bob")]
    [InlineData("signin.failed", null, "Unknown account")]
    [InlineData("user.update", "", "No user")]
    [InlineData("audit.prune", null, "HomePort")]
    public void Entries_name_who_did_them(string action, string? username, string who) =>
        Assert.Equal(who, AuditText.Who(action, username));

    [Fact]
    public void Widget_types_read_as_their_titles()
    {
        var titles = new Dictionary<string, string> { ["customhtml01"] = "Custom HTML 1" };
        var groups = new Dictionary<int, string> { [GroupLevels.User] = "User" };

        Assert.Equal("Custom HTML 1: turned on, visible to User and up",
            AuditText.Detail("homepage.update", "Homepage widget 'customhtml01': enabled True, group 4", groups, titles));
        Assert.Equal("Homepage widget 'gone': refresh", AuditText.Detail("homepage.update", "Homepage widget 'gone': refresh", groups, titles));
        // Only the widget's type, never a name someone typed, is looked up.
        Assert.Equal("Tab 'customhtml01'", AuditText.Detail("tab.create", "Tab 3 'customhtml01'", groups, titles));
    }

    [Fact]
    public void Areas_have_labels_without_trailing_dots()
    {
        Assert.Equal("Homepage", AuditText.AreaOf("homepage.update").Label);
        Assert.Equal("Bookmarks", AuditText.AreaOf("bookmark-category.delete").Label);
        Assert.Equal("Other", AuditText.AreaOf("something.new").Label);
        Assert.All(AuditText.Areas, area => Assert.DoesNotContain('.', area.Label));
    }

    [Theory]
    [InlineData(-20, "just now")]
    [InlineData(-60 * 3, "3 minutes ago")]
    [InlineData(-60 * 60, "1 hour ago")]
    [InlineData(-60 * 60 * 30, "yesterday")]
    [InlineData(-60 * 60 * 40, "2 days ago")]
    [InlineData(60 * 60 * 36, "in 2 days")]
    [InlineData(60 * 60 * 24 * 4 + 60, "in 4 days")]
    [InlineData(-60 * 60 * 24 * 45, "on 4 Nov 2026")]
    public void Times_read_in_words(int seconds, string words)
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(words, RelativeTime.Describe(now.AddSeconds(seconds), now));
    }

    [Fact]
    public void Yesterday_is_the_viewers_calendar_day()
    {
        // 02:00 UTC on the 19th is 21:00 on the 18th five hours west; 23:00 UTC on the 17th, 27 hours earlier, is 18:00 on the 17th there.
        var now = new DateTime(2026, 12, 19, 2, 0, 0, DateTimeKind.Utc);
        var then = now.AddHours(-27);
        var west = TimeZoneInfo.CreateCustomTimeZone("test-west", TimeSpan.FromHours(-5), "test-west", "test-west");

        Assert.Equal("2 days ago", RelativeTime.Describe(then, now));
        Assert.Equal("yesterday", RelativeTime.Describe(then, now, west));
        Assert.Equal("tomorrow", RelativeTime.Describe(now, then, west));
    }

    [Fact]
    public async Task The_users_page_names_groups_and_sign_in_methods_without_numbers()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 7, Name = "Household" });
            db.Users.Add(new User { Username = "in-household", GroupId = 7, PasswordHash = "x", Created = DateTime.UtcNow });
            db.Users.Add(new User { Username = "orphaned", GroupId = 42, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
            var directory = new User { Username = "from-directory", AuthSource = DirectoryIdentity.Provider, Created = DateTime.UtcNow };
            db.Users.Add(directory);
            await db.SaveChangesAsync(Cancel);
            db.ExternalLogins.Add(new ExternalLogin { Provider = "entra", Issuer = "https://login.example/", Subject = "s", UserId = directory.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("users-page-admin", GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri("/admin/users", UriKind.Relative), Cancel);

        Assert.Contains("Household", html, StringComparison.Ordinal);
        Assert.Contains("Unknown group", html, StringComparison.Ordinal);
        Assert.Contains("Directory", html, StringComparison.Ordinal);
        Assert.Contains("Microsoft", html, StringComparison.Ordinal);
        Assert.Contains("More actions for in-household", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"Group \d|\(\d+\)|>local<|\d{4}-\d\d-\d\d \d\d:\d\d"), html);
    }

    [Fact]
    public async Task The_audit_page_shows_entries_in_words()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, UserId = null, Username = "audit-reader", Action = "homepage.update", Detail = "Homepage widget 'plex': enabled True, group 4" });
            await db.SaveChangesAsync(Cancel);
        });
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("audit-page-admin", GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri("/admin/audit", UriKind.Relative), Cancel);

        Assert.Contains("Changed homepage widget", html, StringComparison.Ordinal);
        Assert.Contains("turned on, visible to User and up", html, StringComparison.Ordinal);
        Assert.DoesNotContain("enabled True", html, StringComparison.Ordinal);
        Assert.DoesNotContain("group 4", html, StringComparison.Ordinal);
    }
}
