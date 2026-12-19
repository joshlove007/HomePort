using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed partial class SessionConsoleTests : IClassFixture<HomePortFactory>
{
    private const string FirefoxOnWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0";
    private const string SafariOnIPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1";

    private static readonly Uri SessionsPage = new("/account/sessions", UriKind.Relative);

    private readonly HomePortFactory _factory;

    public SessionConsoleTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("203.0.113.57", "203.0.113.0/24")]
    [InlineData("::ffff:198.51.100.200", "198.51.100.0/24")]
    [InlineData("2001:db8:abcd:12:34::1", "2001:db8:abcd::/48")]
    [InlineData("2001:db8:ab:ffff::9", "2001:db8:ab::/48")]
    [InlineData(null, "Unknown")]
    [InlineData("not an address", "Unknown")]
    public void Addresses_are_shown_as_their_network(string? address, string expected) =>
        Assert.Equal(expected, SessionDisplay.Network(address));

    [Theory]
    [InlineData(FirefoxOnWindows, "Firefox on Windows")]
    [InlineData(SafariOnIPhone, "Safari on iOS")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 Edg/126.0.0.0", "Edge on Windows")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Mobile Safari/537.36", "Chrome on Android")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15", "Safari on macOS")]
    [InlineData("curl/8.8.0", "curl")]
    [InlineData("", "Unknown device")]
    [InlineData("SomethingElse/1.0", "Unknown device")]
    public void User_agents_are_summarised_as_browser_and_system(string userAgent, string expected) =>
        Assert.Equal(expected, SessionDisplay.Device(userAgent));

    [Fact]
    public async Task The_page_lists_only_the_callers_own_sessions_without_full_addresses()
    {
        var mine = await _factory.AddUserAsync("console-lister", GroupLevels.User);
        var theirs = await _factory.AddUserAsync("console-stranger", GroupLevels.User);
        using var client = await SignInAsync(mine, "203.0.113.57", FirefoxOnWindows);
        using var phone = await SignInAsync(mine, "2001:db8:abcd:12::5", SafariOnIPhone);
        using var stranger = await SignInAsync(theirs, "198.51.100.7", FirefoxOnWindows);

        var html = await client.GetStringAsync(SessionsPage, Ct);

        Assert.Contains("203.0.113.0/24", html, StringComparison.Ordinal);
        Assert.Contains("2001:db8:abcd::/48", html, StringComparison.Ordinal);
        Assert.Contains("Firefox on Windows", html, StringComparison.Ordinal);
        Assert.Contains("Safari on iOS", html, StringComparison.Ordinal);
        Assert.Contains("This device", html, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.57", html, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100", html, StringComparison.Ordinal);
        Assert.Single(RevokeButton().Matches(html));
        foreach (var id in await SessionIdsAsync(mine))
        {
            Assert.DoesNotContain(id, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Signing_out_another_session_ends_only_that_one_and_is_audited()
    {
        var user = await _factory.AddUserAsync("console-one", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.10", FirefoxOnWindows);
        using var phone = await SignInAsync(user, "203.0.113.11", SafariOnIPhone);
        var html = await client.GetStringAsync(SessionsPage, Ct);
        var handle = WebUtility.HtmlDecode(RevokeButton().Match(html).Groups["value"].Value);

        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.10", SessionsPage, html, "session-revoke", ("Revoke", handle));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Signed out Safari on iOS.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await phone.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(SessionsPage, Ct)).StatusCode);
        var audit = await AuditAsync(user.Id, "session.revoke");
        Assert.Equal("Safari on iOS, 203.0.113.0/24", Assert.Single(audit).Detail);
    }

    [Fact]
    public async Task Signing_out_all_other_sessions_keeps_the_current_one()
    {
        var user = await _factory.AddUserAsync("console-others", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.20", FirefoxOnWindows);
        using var second = await SignInAsync(user, "203.0.113.21", SafariOnIPhone);
        using var third = await SignInAsync(user, "203.0.113.22", SafariOnIPhone);
        await AddExpiredSessionAsync(user, "expired-others");
        var html = await client.GetStringAsync(SessionsPage, Ct);

        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.20", SessionsPage, html, "session-others");

        Assert.Contains("Signed out 2 other sessions.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await second.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await third.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal("2 session(s)", Assert.Single(await AuditAsync(user.Id, "session.revoke-others")).Detail);
        await _factory.UpdateAsync(async db => Assert.True((await db.Sessions.SingleAsync(s => s.Id == "expired-others", Ct)).Revoked));
    }

    [Fact]
    public async Task Someone_elses_session_cannot_be_ended_with_a_crafted_value()
    {
        var user = await _factory.AddUserAsync("console-crafter", GroupLevels.User);
        var victim = await _factory.AddUserAsync("console-victim", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.30", FirefoxOnWindows);
        using var victimClient = await SignInAsync(victim, "203.0.113.31", FirefoxOnWindows);
        var victimSession = Assert.Single(await SessionIdsAsync(victim));
        var html = await client.GetStringAsync(SessionsPage, Ct);

        foreach (var crafted in new[] { SessionConsole.Handle(victimSession), victimSession })
        {
            using var response = await SigninFixture.PostFormAsync(client, "203.0.113.30", SessionsPage, html, "session-revoke", ("Revoke", crafted));
            Assert.Contains("That session has already ended.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.OK, (await victimClient.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Empty(await AuditAsync(user.Id, "session.revoke"));
    }

    [Fact]
    public async Task The_current_session_signs_out_through_the_sign_out_endpoint()
    {
        var user = await _factory.AddUserAsync("console-current", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.40", FirefoxOnWindows);
        var html = await client.GetStringAsync(SessionsPage, Ct);

        Assert.Contains("formaction=\"/signout\"", html, StringComparison.Ordinal);
        var current = SessionConsole.Handle(Assert.Single(await SessionIdsAsync(user)));
        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.40", SessionsPage, html, "session-revoke", ("Revoke", current));

        Assert.Contains("Use Sign out", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(SessionsPage, Ct)).StatusCode);
    }

    [Fact]
    public async Task Imported_Organizr_sessions_are_labelled_and_can_be_ended()
    {
        var user = await _factory.AddUserAsync("console-imported", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.50", FirefoxOnWindows);
        await _factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session
            {
                Id = "organizr:synthetic-imported-session",
                UserId = user.Id,
                Created = DateTime.UtcNow.AddDays(-3),
                LastSeen = DateTime.UtcNow.AddDays(-3),
                Expires = DateTime.UtcNow.AddDays(3),
                IpAddress = "192.0.2.44",
                UserAgent = SafariOnIPhone,
            });
            await db.SaveChangesAsync(Ct);
        });
        var html = await client.GetStringAsync(SessionsPage, Ct);
        Assert.Contains("Imported from Organizr", html, StringComparison.Ordinal);

        using var response = await SigninFixture.PostFormAsync(
            client, "203.0.113.50", SessionsPage, html, "session-revoke", ("Revoke", SessionConsole.Handle("organizr:synthetic-imported-session")));

        Assert.DoesNotContain("Imported from Organizr", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.True((await db.Sessions.SingleAsync(s => s.Id == "organizr:synthetic-imported-session", Ct)).Revoked));
        Assert.Equal("Safari on iOS, 192.0.2.0/24 (imported from Organizr)", Assert.Single(await AuditAsync(user.Id, "session.revoke")).Detail);
    }

    [Fact]
    public async Task A_session_that_expired_after_listing_is_still_revoked_and_reported_ended()
    {
        var user = await _factory.AddUserAsync("console-expired-late", GroupLevels.User);
        var admin = await _factory.AddUserAsync("console-expired-admin", GroupLevels.Admin);
        using var client = await SignInAsync(user, "203.0.113.55", FirefoxOnWindows);
        using var adminClient = await SignInAsync(admin, "203.0.113.56", FirefoxOnWindows);
        string[] ids = ["organizr:expired-late-own", "organizr:expired-late-admin"];
        await _factory.UpdateAsync(async db =>
        {
            foreach (var id in ids)
            {
                db.Sessions.Add(new Session
                {
                    Id = id, UserId = user.Id, Created = DateTime.UtcNow.AddDays(-1), LastSeen = DateTime.UtcNow.AddDays(-1),
                    Expires = DateTime.UtcNow.AddHours(1), IpAddress = "192.0.2.9", UserAgent = SafariOnIPhone,
                });
            }

            await db.SaveChangesAsync(Ct);
        });
        var html = await client.GetStringAsync(SessionsPage, Ct);
        await _factory.UpdateAsync(db => db.Sessions.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1)), Ct));

        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.55", SessionsPage, html, "session-revoke", ("Revoke", SessionConsole.Handle(ids[0])));
        var adminError = await AsStaffAsync(admin, (db, caller) => SessionActions.RevokeForUserAsync(db, caller, user.Id, SessionConsole.Handle(ids[1]), TimeProvider.System, Ct));

        Assert.Contains("Signed out Safari on iOS.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Null(adminError);
        await _factory.UpdateAsync(async db => Assert.All(await db.Sessions.Where(s => ids.Contains(s.Id)).ToListAsync(Ct), s => Assert.True(s.Revoked)));
    }

    [Fact]
    public async Task A_password_sign_in_records_its_method()
    {
        User user = null!;
        await _factory.UpdateAsync(async db =>
        {
            user = new User { Username = "console-method", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, "synthetic-pass-1");
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        using var client = _factory.AnonymousClient();

        using var login = await SigninFixture.CompatLoginAsync(client, "203.0.113.60", ("username", "console-method"), ("password", "synthetic-pass-1"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        await _factory.UpdateAsync(async db => Assert.Equal("local", (await db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct)).Method));
        Assert.Contains("with Password", await client.GetStringAsync(SessionsPage, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Requests_signed_in_by_the_compat_cookie_alone_update_last_seen()
    {
        await _factory.UpdateAsync(async db =>
        {
            var user = new User { Username = "console-compat-seen", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, "synthetic-pass-2");
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        using var login = await SigninFixture.CompatLoginAsync(_factory.AnonymousClient(), "203.0.113.65", ("username", "console-compat-seen"), ("password", "synthetic-pass-2"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
        var stale = DateTime.UtcNow.AddMinutes(-10);
        await _factory.UpdateAsync(db => db.Sessions.Where(s => s.User!.Username == "console-compat-seen").ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeen, stale), Ct));

        using var client = _factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, SessionsPage);
        request.Headers.Add("Cookie", $"{name}={token}");
        using var response = await client.SendAsync(request, Ct);
        await _factory.Services.GetRequiredService<SessionTouches>().FlushAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _factory.UpdateAsync(async db =>
            Assert.True((await db.Sessions.SingleAsync(s => s.User!.Username == "console-compat-seen", Ct)).LastSeen > stale.AddMinutes(5)));
    }

    [Fact]
    public async Task Sign_out_all_other_sessions_stays_available_with_no_other_live_session()
    {
        var user = await _factory.AddUserAsync("console-alone", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.66", FirefoxOnWindows);
        await AddExpiredSessionAsync(user, "organizr:expired-alone");

        var html = await client.GetStringAsync(SessionsPage, Ct);
        var form = html[html.LastIndexOf("<form", html.IndexOf("value=\"session-others\"", StringComparison.Ordinal), StringComparison.Ordinal)..];
        Assert.DoesNotContain("hidden", form[..form.IndexOf('>', StringComparison.Ordinal)], StringComparison.Ordinal);

        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.66", SessionsPage, html, "session-others");

        Assert.Contains("Signed out 0 other sessions.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.True((await db.Sessions.SingleAsync(s => s.Id == "organizr:expired-alone", Ct)).Revoked));
    }

    [Theory]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.Admin, false)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.User, true)]
    [InlineData(GroupLevels.Admin, GroupLevels.CoAdmin, true)]
    [InlineData(GroupLevels.Admin, GroupLevels.Admin, true)]
    public async Task Admins_end_anyones_sessions_and_co_admins_only_below_them(int callerGroup, int targetGroup, bool allowed)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var staff = await _factory.AddUserAsync($"console-staff-{suffix}", callerGroup);
        var target = await _factory.AddUserAsync($"console-target-{suffix}", targetGroup);
        using var staffClient = await SignInAsync(staff, "203.0.113.70", FirefoxOnWindows);
        using var targetClient = await SignInAsync(target, "203.0.113.71", SafariOnIPhone);
        var handle = SessionConsole.Handle(Assert.Single(await SessionIdsAsync(target)));

        var error = await AsStaffAsync(staff, (db, caller) => SessionActions.RevokeForUserAsync(db, caller, target.Id, handle, TimeProvider.System, Ct));

        Assert.Equal(allowed, error is null);
        Assert.Equal(allowed ? HttpStatusCode.Redirect : HttpStatusCode.OK, (await targetClient.GetAsync(SessionsPage, Ct)).StatusCode);
        var audit = await AuditAsync(staff.Id, "user.session.revoke");
        if (allowed)
        {
            Assert.Equal($"User {target.Id} '{target.Username}': Safari on iOS, 203.0.113.0/24", Assert.Single(audit).Detail);
        }
        else
        {
            Assert.Empty(audit);
        }
    }

    [Fact]
    public async Task Sign_out_everywhere_from_the_sessions_view_follows_the_same_rule_and_is_audited()
    {
        var coAdmin = await _factory.AddUserAsync("console-co-everywhere", GroupLevels.CoAdmin);
        var otherCoAdmin = await _factory.AddUserAsync("console-co-protected", GroupLevels.CoAdmin);
        var user = await _factory.AddUserAsync("console-everywhere", GroupLevels.User);
        using var coAdminClient = await SignInAsync(coAdmin, "203.0.113.80", FirefoxOnWindows);
        using var protectedClient = await SignInAsync(otherCoAdmin, "203.0.113.81", FirefoxOnWindows);
        using var userClient = await SignInAsync(user, "203.0.113.82", FirefoxOnWindows);
        await AddExpiredSessionAsync(user, "organizr:expired-everywhere");

        Assert.NotNull(await AsStaffAsync(coAdmin, (db, caller) => SessionActions.SignOutEverywhereAsync(db, caller, otherCoAdmin.Id, TimeProvider.System, Ct)));
        Assert.NotNull(await AsStaffAsync(coAdmin, (db, caller) => SessionActions.SignOutEverywhereAsync(db, caller, coAdmin.Id, TimeProvider.System, Ct)));
        Assert.Null(await AsStaffAsync(coAdmin, (db, caller) => SessionActions.SignOutEverywhereAsync(db, caller, user.Id, TimeProvider.System, Ct)));

        Assert.Equal(HttpStatusCode.OK, (await coAdminClient.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await protectedClient.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await userClient.GetAsync(SessionsPage, Ct)).StatusCode);
        Assert.Equal($"User {user.Id} 'console-everywhere': 1 session(s)", Assert.Single(await AuditAsync(coAdmin.Id, "user.signout-all")).Detail);
        await _factory.UpdateAsync(async db => Assert.True((await db.Sessions.SingleAsync(s => s.Id == "organizr:expired-everywhere", Ct)).Revoked));
    }

    [Fact]
    public async Task Co_admins_can_open_the_sessions_view_and_users_cannot()
    {
        var coAdmin = await _factory.AddUserAsync("console-co-viewer", GroupLevels.CoAdmin);
        var admin = await _factory.AddUserAsync("console-admin-viewed", GroupLevels.Admin);
        var user = await _factory.AddUserAsync("console-user-viewer", GroupLevels.User);
        using var adminClient = await SignInAsync(admin, "203.0.113.90", SafariOnIPhone);
        using var coAdminClient = await SignInAsync(coAdmin, "203.0.113.91", FirefoxOnWindows);
        using var userClient = await SignInAsync(user, "203.0.113.92", FirefoxOnWindows);
        var url = new Uri($"/admin/users/{admin.Id}/sessions", UriKind.Relative);

        using var allowed = await coAdminClient.GetAsync(url, Ct);
        using var denied = await userClient.GetAsync(url, Ct);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var html = await allowed.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Safari on iOS", html, StringComparison.Ordinal);
        Assert.Contains("Only an admin can sign out admins and co-admins", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task The_admin_sessions_view_names_the_single_sign_on_provider()
    {
        var admin = await _factory.AddUserAsync("console-sso-viewer", GroupLevels.Admin);
        var user = await _factory.AddUserAsync("console-sso-user", GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1), Method = "oidc:entra" });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await SignInAsync(admin, "203.0.113.96", FirefoxOnWindows);

        var html = await client.GetStringAsync(new Uri($"/admin/users/{user.Id}/sessions", UriKind.Relative), Ct);

        Assert.Contains("With Microsoft", html, StringComparison.Ordinal);
        Assert.DoesNotContain("single sign-on (entra)", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_account_hub_is_in_the_user_menu_and_links_the_account_pages()
    {
        var user = await _factory.AddUserAsync("console-hub", GroupLevels.User);
        using var client = await SignInAsync(user, "203.0.113.95", FirefoxOnWindows);

        Assert.Contains("<a href=\"/account\">Account</a>", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
        var hub = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);
        Assert.Contains("href=\"/account/security\"", hub, StringComparison.Ordinal);
        Assert.Contains("href=\"/account/sessions\"", hub, StringComparison.Ordinal);
    }

    private async Task<HttpClient> SignInAsync(User user, string ip, string userAgent)
    {
        var client = _factory.AnonymousClient();
        client.DefaultRequestHeaders.Add("User-Agent", userAgent);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/test/signin?user={user.Id.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return client;
    }

    // A session that ran out on its own: still revoked (a re-import could extend an imported one), but not counted.
    private Task AddExpiredSessionAsync(User user, string id) => _factory.UpdateAsync(async db =>
    {
        db.Sessions.Add(new Session
        {
            Id = id,
            UserId = user.Id,
            Created = DateTime.UtcNow.AddDays(-2),
            LastSeen = DateTime.UtcNow.AddDays(-2),
            Expires = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync(Ct);
    });

    private async Task<List<string>> SessionIdsAsync(User user)
    {
        List<string> ids = [];
        await _factory.UpdateAsync(async db => ids = await db.Sessions.Where(s => s.UserId == user.Id && !s.Revoked).Select(s => s.Id).ToListAsync(Ct));
        return ids;
    }

    private async Task<List<AuditEntry>> AuditAsync(int userId, string action)
    {
        List<AuditEntry> entries = [];
        await _factory.UpdateAsync(async db => entries = await db.AuditLog.Where(a => a.UserId == userId && a.Action == action).ToListAsync(Ct));
        return entries;
    }

    // Runs an admin change the way AdminPage.ChangeAsync does: re-resolve the caller, then act, in one transaction.
    private async Task<AdminError?> AsStaffAsync(User staff, Func<HomePortDb, CurrentUser, Task<AdminError?>> change)
    {
        var sessionId = Assert.Single(await SessionIdsAsync(staff));
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var opened = new CurrentUser(staff.Id, staff.Username, staff.GroupId, sessionId);
        return await AdminWrite.RunAsync(db, async () =>
            await AdminPage.ResolveCallerAsync(db, opened, DateTime.UtcNow, Ct) is { } caller ? await change(db, caller) : AdminError.NotAuthorized, Ct);
    }

    [GeneratedRegex("""<button[^>]*name="Revoke"[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex RevokeButton();
}

public sealed class UserPageLoadsTests
{
    [Fact]
    public void An_address_change_during_the_first_load_still_loads_the_new_user()
    {
        var loads = new UserPageLoads();
        loads.Started(1);

        // The address moved to user 2 before user 1's data arrived.
        Assert.True(loads.NeedsLoad(2));
        loads.Started(2);
        loads.Ended(1);
        Assert.False(loads.Accept(1, addressUserId: 2));
        Assert.Null(loads.LoadedFor);
        loads.Ended(2);

        Assert.True(loads.Accept(2, addressUserId: 2));
        Assert.Equal(2, loads.LoadedFor);
        Assert.False(loads.NeedsLoad(2));
    }

    [Fact]
    public void Going_back_to_a_user_whose_load_is_running_waits_for_that_load()
    {
        var loads = new UserPageLoads();
        loads.Started(1);
        Assert.True(loads.NeedsLoad(2));
        loads.Started(2);

        // Back at user 1: its first load is still running, so no second one, and it is shown when it arrives.
        Assert.False(loads.NeedsLoad(1));
        loads.Ended(1);
        Assert.True(loads.Accept(1, addressUserId: 1));
        loads.Ended(2);
        Assert.False(loads.Accept(2, addressUserId: 1));
        Assert.Equal(1, loads.LoadedFor);
    }

    [Fact]
    public void A_failed_load_can_be_retried()
    {
        var loads = new UserPageLoads();
        loads.Started(3);
        loads.Ended(3);

        Assert.True(loads.NeedsLoad(3));
    }
}
