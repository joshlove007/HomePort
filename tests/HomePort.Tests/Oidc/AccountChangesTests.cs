using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace HomePort.Tests.Oidc;

/// <summary>
/// Confirming it's you before an Admin's or Co-Admin's sign-in details change, someone becomes one, an API token is made or
/// widened, or the sign-in settings change: on the admin pages, in the admin API and in the Organizr-compatible one.
/// </summary>
public sealed partial class AccountChangesTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string Next = "Another-horse-2";
    private const string Needed = "stepup.needs-2fa";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_the_users_page_a_password_is_given_in_a_tab_of_its_own(bool required)
    {
        await SaveAsync(Confirmed.EveryTime(required));
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var other = await _test.AddUserAsync("bob", GroupLevels.CoAdmin);
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);

        // An ordinary user's needs nothing more.
        Assert.Null(await SetPasswordAsync(caller, kid.Id));
        Assert.Null(await ResetAsync(caller, kid.Id));
        Assert.Null(await EditAsync(caller, kid.Id, f => f.Email = "kid2@example.test"));

        Func<Task<AdminError?>>[] changes =
        [
            () => SetPasswordAsync(caller, other.Id),
            () => ResetAsync(caller, other.Id),
            () => EditAsync(caller, other.Id, f => f.Username = "bobby"),
            () => EditAsync(caller, other.Id, f => f.Email = "bob2@example.test"),
            () => EditAsync(caller, other.Id, f => f.OtherEmails = "bob3@example.test"),
            () => EditAsync(caller, caller.Id!.Value, f => f.Email = "alice2@example.test"),
            () => EditAsync(caller, kid.Id, f => f.GroupId = GroupLevels.CoAdmin),
            () => AddAdminAsync(caller),
        ];
        foreach (var change in changes)
        {
            var before = await StateAsync();
            Assert.Equal(Needed, (await change())?.Code);
            Assert.Contains("That password isn't right", await GivePasswordAsync(client, "wrong-password"), StringComparison.Ordinal);
            Assert.Equal(Needed, (await change())?.Code);
            Assert.Equal(before, await StateAsync());

            Assert.Null(await GivePasswordAsync(client, Password));
            Assert.Null(await change());
            Assert.NotEqual(before, await StateAsync());
        }

        // A name to show isn't a sign-in detail.
        Assert.Null(await EditAsync(caller, other.Id, f => f.DisplayName = "Bob"));
        // One password, one change.
        Assert.Equal(Needed, (await SetPasswordAsync(caller, other.Id))?.Code);
    }

    [Fact]
    public async Task A_refused_change_keeps_the_confirmation_and_opening_the_page_again_doesnt_renew_it()
    {
        await SaveAsync(Confirmed.EveryTime());
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        await _test.AddUserAsync("taken", GroupLevels.User);
        Assert.Null(await GivePasswordAsync(client, Password));

        Assert.Equal(409, (await EditAsync(caller, admin.Id, f => f.Username = "taken"))?.Status);
        // Confirmed already, so the page goes on without asking.
        using (var open = await client.GetAsync(new Uri("/account/confirm", UriKind.Relative), Ct))
        {
            Assert.EndsWith("/oidc/confirmed?confirm=ok", open.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        Assert.Null(await EditAsync(caller, admin.Id, f => f.Username = "alice2"));
        Assert.Equal(Needed, (await EditAsync(caller, admin.Id, f => f.Username = "alice3"))?.Code);

        // Another session of theirs isn't confirmed by this one.
        using var second = await _test.SignedInClientAsync(admin);
        Assert.Null(await GivePasswordAsync(second, Password));
        Assert.Equal(Needed, (await EditAsync(caller, admin.Id, f => f.Username = "alice3"))?.Code);
    }

    [Fact]
    public async Task Someone_with_a_code_gives_that_and_not_the_password()
    {
        await SaveAsync(Confirmed.EveryTime(false));
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var secret = await GiveCodeAsync(admin);
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);

        var page = await client.GetStringAsync(new Uri("/account/confirm", UriKind.Relative), Ct);
        Assert.Contains("name=\"Code\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Password\"", page, StringComparison.Ordinal);
        Assert.Equal("stepup.code", (await SetPasswordAsync(caller, other.Id))?.Code);
        Assert.Null(await SetPasswordAsync(caller, other.Id, Totp.Code(secret, step)));
        Assert.Equal("stepup.code", (await ResetAsync(caller, other.Id, Totp.Code(secret, step)))?.Code);
        Assert.Null(await ResetAsync(caller, other.Id, Totp.Code(secret, step + 1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_code_covers_the_next_settings_in_that_session_but_not_what_takes_a_new_one(bool required)
    {
        await SaveAsync(new StepUpSettings { Required = required });
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var secret = await GiveCodeAsync(admin);
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

        Assert.Equal("stepup.code", (await NewTabAsync(caller, 8001, null))?.Code);
        Assert.Null(await NewTabAsync(caller, 8001, code));
        Assert.Null(await NewTabAsync(caller, 8002, null));
        Assert.Null(await OnPageAsync(caller, call => call.ConfirmAsync(ConfirmGroup.SignIn, Ct, need: ConfirmNeed.SecondStep)));

        // Another session and what asks every time still ask. The used code again isn't a wrong try.
        Assert.Equal("stepup.code", (await NewTabAsync(caller with { SessionId = "another" }, 8003, null))?.Code);
        for (var i = 0; i <= FreshCode.Attempts; i++)
        {
            var again = await OnPageAsync(caller, call => SignInProof.RequireAsync(call, ConfirmGroup.StrongTokens, code, "admin-high-code", Ct, ConfirmNeed.SecondStep));
            Assert.Equal(("stepup.code", FreshCode.UsedMessage), (again?.Code, again?.Message));
        }

        Assert.Equal("stepup.code", (await OnPageAsync(caller, call => SignInProof.RequireAsync(call, ConfirmGroup.Plans, null, "plan-approve-code", Ct, ConfirmNeed.SecondStep)))?.Code);
        Assert.Null(await NewTabAsync(caller, 8004, null));

        Assert.Null(await SetPasswordAsync(caller, other.Id));
        Assert.Null(await NewTabAsync(caller, 8005, null));
    }

    [Fact]
    public async Task A_code_stops_counting_when_the_account_changes()
    {
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var secret = await GiveCodeAsync(admin);
        Assert.Null(await NewTabAsync(caller, 8001, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))));
        Assert.Null(await NewTabAsync(caller, 8002, null));

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, User.NewSecurityStamp()), Ct);
        }

        Assert.NotNull(await OnPageAsync(caller, call => call.ConfirmAsync(ConfirmGroup.Apps, Ct)));
    }

    // What the Tabs page does with a tab on another port of the same server.
    private Task<AdminError?> NewTabAsync(CurrentUser caller, int port, string? code) =>
        OnPageAsync(caller, call => HomePort.Web.Tabs.TabSites.CheckAsync(call.Db, call.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>(),
            [$"http://apps.example.com:{port}/"], cancellationToken => (call with { Confirmation = new Confirmation(code) }).ConfirmAsync(ConfirmGroup.Apps, cancellationToken), Ct));

    [Theory]
    [InlineData(8, 470, true)]
    [InlineData(8, 490, false)]
    [InlineData(1, 61, false)]
    public async Task A_sign_in_with_a_second_step_counts_for_the_settings_hours_but_not_where_every_time_asks(int hours, int age, bool counts)
    {
        await SaveAsync(new StepUpSettings { Hours = hours });
        var (_, caller, client) = await SignedInWithProviderAsync(true);
        using var _1 = client;
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        await AgeAsync(age);

        Assert.Equal(counts ? null : Needed, (await SetPasswordAsync(caller, other.Id))?.Code);
        Assert.Equal("token.high-needs-2fa", (await TokenAsync(caller, AgentScopes.AdminHigh)).Error?.Code);
        Assert.Equal(counts ? null : Needed, (await TokenAsync(caller, AgentScopes.Read)).Error?.Code);
        Assert.Equal(counts, await SaveProviderAsync(caller, "one") is null);
    }

    [Fact]
    public async Task A_code_nobody_checked_because_single_sign_on_counted_is_not_remembered()
    {
        await SaveAsync(new StepUpSettings { Hours = 1 });
        var (admin, caller, client) = await SignedInWithProviderAsync(true);
        using var _1 = client;
        await GiveCodeAsync(admin);

        Assert.Null(await OnPageAsync(caller, call => call.ConfirmAsync(ConfirmGroup.SignIn, Ct, "000000", ConfirmNeed.SecondStep)));
        await AgeAsync(61);
        Assert.Equal("stepup.code", (await OnPageAsync(caller, call => call.ConfirmAsync(ConfirmGroup.SignIn, Ct, need: ConfirmNeed.SecondStep)))?.Code);
    }

    [Fact]
    public async Task The_only_admin_with_single_sign_on_alone_confirms_there()
    {
        var (_, caller, client) = await SignedInWithProviderAsync(false);
        using var _1 = client;
        await SaveAsync(Confirmed.EveryTime());
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);

        Assert.Equal(Needed, (await EditAsync(caller, kid.Id, f => f.GroupId = GroupLevels.Admin))?.Code);
        Assert.Equal("ok", await ConfirmAsync(client));
        Assert.Null(await EditAsync(caller, kid.Id, f => f.GroupId = GroupLevels.Admin));

        var (status, body) = await AdminApiAsync(client, HttpMethod.Post, $"/users/{kid.Id}/reset-2fa", null);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("/oidc/keycloak/confirm?signins=1", body.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal("ok", await ConfirmAsync(client));
        Assert.Equal(HttpStatusCode.NoContent, (await AdminApiAsync(client, HttpMethod.Post, $"/users/{kid.Id}/reset-2fa", null)).Status);

        // Saving their only provider and correcting it takes one confirmation.
        Assert.NotNull(await SaveProviderAsync(caller, "wrong"));
        await SaveAsync(new StepUpSettings());
        await AgeAsync(30);
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-2)), Ct));
        await _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));
        Assert.Equal("ok", await ConfirmAsync(client));
        Assert.Null(await SaveProviderAsync(caller, "wrong"));
        Assert.Null(await SaveProviderAsync(caller, "right"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_nothing_to_confirm_with_it_stops_and_says_what_to_do_but_the_command_line_works(bool required)
    {
        await SaveAsync(Confirmed.EveryTime(required));
        var (admin, caller, client) = await SignedInAsync(null);
        using var _1 = client;
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);
        await AgeAsync(11);

        var refused = await EditAsync(caller, kid.Id, f => f.GroupId = GroupLevels.Admin);
        Assert.Equal((Needed, SignInProof.NothingYet), (refused?.Code, refused?.Message));
        Assert.Equal(Needed, (await TokenAsync(caller, AgentScopes.Read)).Error?.Code);
        var (status, body) = await AdminApiAsync(client, HttpMethod.Patch, $"/users/{admin.Id}", new { email = "alice2@example.test" });
        Assert.Equal((HttpStatusCode.Forbidden, SignInProof.NothingYet), (status, body.GetProperty("title").GetString()));
        Assert.Equal(SignInProof.NothingYet, await SaveProviderAsync(caller, "one"));

        // While no second step is asked for, a sign-in just now does for the settings, as for a code of their own. Nowhere else.
        await AgeAsync(1);
        Assert.Equal(required ? SignInProof.NothingYet : null, await SaveProviderAsync(caller, "one"));
        Assert.Equal(Needed, (await EditAsync(caller, kid.Id, f => f.GroupId = GroupLevels.Admin))?.Code);
        Assert.Equal(Needed, (await TokenAsync(caller, AgentScopes.Read)).Error?.Code);
        Assert.Equal("token.high-needs-2fa", (await TokenAsync(caller, AgentScopes.AdminHigh)).Error?.Code);

        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.Null(await UserSignIns.ResetTwoFactorAsync(scope.ServiceProvider, AdminCommands.Caller, admin.Id, Ct));
        var (made, error) = await ApiTokensAdmin.CreateAsync(AdminCall.ForCommandLine(scope.ServiceProvider),
            new ApiTokensAdmin.TokenRequest("script", 30, [AgentScopes.Read]) { ForUser = admin.Username }, Ct);
        Assert.Null(error);
        Assert.NotNull(made);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_provider_and_the_settings_take_one_password_for_a_session(bool required)
    {
        await SaveAsync(new StepUpSettings { Required = required });
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        using var second = await _test.SignedInClientAsync(admin);
        var elsewhere = await _test.WithDbAsync(db => db.Sessions.Where(s => s.Id != caller.SessionId).Select(s => s.Id).SingleAsync(Ct));

        Assert.Equal("Confirm it's you first.", await SaveProviderAsync(caller, "one"));
        Assert.Equal(Needed, (await LoosenAsync(caller))?.Code);

        Assert.Null(await GivePasswordAsync(client, Password));
        Assert.Null(await SaveProviderAsync(caller, "one"));
        Assert.Null(await SaveProviderAsync(caller, "two"));
        Assert.NotNull(await SaveProviderAsync(caller with { SessionId = elsewhere }, "three"));
        // Loosening the setting asks again, once.
        Assert.Equal(Needed, (await LoosenAsync(caller))?.Code);
        Assert.Null(await GivePasswordAsync(client, Password));
        Assert.Null(await LoosenAsync(caller));
    }

    [Fact]
    public async Task The_admin_api_takes_the_password_in_the_body_of_a_session()
    {
        await SaveAsync(Confirmed.EveryTime(false));
        var (_, _, client) = await SignedInAsync(Password);
        using var _1 = client;
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);

        (HttpMethod Method, string Path, Func<string?, object> Body)[] calls =
        [
            (HttpMethod.Put, $"/users/{other.Id}/password", p => new { password = Next, currentPassword = p }),
            (HttpMethod.Post, $"/users/{other.Id}/reset-2fa", p => new { currentPassword = p }),
            (HttpMethod.Patch, $"/users/{other.Id}", p => new { username = "bobby", currentPassword = p }),
            (HttpMethod.Patch, $"/users/{other.Id}", p => new { email = "bob2@example.test", currentPassword = p }),
            (HttpMethod.Patch, $"/users/{kid.Id}", p => new { group = "Co-Admin", currentPassword = p }),
            (HttpMethod.Post, "/users", p => new { username = "carol", password = Next, email = "carol@example.test", group = "Admin", currentPassword = p }),
        ];
        foreach (var (method, path, body) in calls)
        {
            var before = await StateAsync();
            var missing = await AdminApiAsync(client, method, path, body(null));
            Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), (missing.Status, missing.Body.GetProperty("code").GetString()));
            Assert.Contains("send your password as currentPassword", missing.Body.GetProperty("title").GetString(), StringComparison.Ordinal);
            var wrong = await AdminApiAsync(client, method, path, body("wrong-password"));
            Assert.Equal((HttpStatusCode.Forbidden, "stepup.password"), (wrong.Status, wrong.Body.GetProperty("code").GetString()));
            Assert.Equal(before, await StateAsync());

            Assert.True((int)(await AdminApiAsync(client, method, path, body(Password))).Status < 300, path);
            Assert.NotEqual(before, await StateAsync());
        }

        // What isn't a sign-in detail, and an ordinary user's, needs nothing.
        var plain = await _test.AddUserAsync("plain", GroupLevels.User);
        Assert.Equal(HttpStatusCode.OK, (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{other.Id}", new { displayName = "Bob" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AdminApiAsync(client, HttpMethod.Put, $"/users/{plain.Id}/password", new { password = Next })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AdminApiAsync(client, HttpMethod.Post, $"/users/{plain.Id}/reset-2fa", null)).Status);
    }

    [Fact]
    public async Task Taking_another_admin_out_asks_on_the_pages_and_in_both_apis()
    {
        await SaveAsync(Confirmed.EveryTime(false));
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;

        Func<int, Task<AdminError?>>[] pages =
        [
            id => EditAsync(caller, id, f => f.GroupId = GroupLevels.User),
            id => EditAsync(caller, id, f => f.Locked = true),
            id => EditAsync(caller, id, f => f.Disabled = true),
            id => OnPageAsync(caller, call => UserFormSave.GuardOtherAdminAsync(call.Services, caller, id, () =>
                SessionActions.SignOutEverywhereAsync(call.Db, caller, id, TimeProvider.System, Ct), Ct)),
            id => OnPageAsync(caller, call => UserFormSave.GuardOtherAdminAsync(call.Services, caller, id, () => UserFormSave.DeleteAsync(call.Db, caller, id, TimeProvider.System, Ct), Ct)),
        ];
        Func<int, string?, Task<HttpStatusCode>>[] apis =
        [
            async (id, p) => (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{id}", new { group = "User", currentPassword = p })).Status,
            async (id, p) => (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{id}", new { disabled = true, currentPassword = p })).Status,
            async (id, p) => (await AdminApiAsync(client, HttpMethod.Delete, $"/users/{id}/sessions", p is null ? null : new { currentPassword = p })).Status,
            async (id, p) => (await AdminApiAsync(client, HttpMethod.Delete, $"/users/{id}", p is null ? null : new { currentPassword = p })).Status,
            (id, p) => CompatAsync(client, id, new { group_id = GroupLevels.User, current_password = p }),
            (id, p) => CompatAsync(client, id, new { locked = "1", current_password = p }),
            (id, p) => CompatDeleteAsync(client, id, p),
        ];
        var n = 0;
        foreach (var level in new[] { GroupLevels.Admin, GroupLevels.CoAdmin })
        {
            foreach (var change in pages)
            {
                var target = await TargetAsync(level);
                Assert.Equal(Needed, (await change(target.Id))?.Code);
                Assert.True(await AsBeforeAsync(target));
                Assert.Null(await GivePasswordAsync(client, Password));
                Assert.Null(await change(target.Id));
                Assert.False(await AsBeforeAsync(target));
            }

            foreach (var change in apis)
            {
                var target = await TargetAsync(level);
                Assert.Equal(HttpStatusCode.Forbidden, await change(target.Id, null));
                Assert.Equal(HttpStatusCode.Forbidden, await change(target.Id, "wrong-password"));
                Assert.True(await AsBeforeAsync(target));
                Assert.True((int)await change(target.Id, Password) < 300);
                Assert.False(await AsBeforeAsync(target));
            }
        }

        // An ordinary user's needs nothing more, nor does signing yourself out.
        foreach (var change in pages.Skip(1))
        {
            Assert.Null(await change((await TargetAsync(GroupLevels.User)).Id));
        }

        foreach (var change in apis.Skip(1).Where((_, i) => i != 3))
        {
            Assert.True((int)await change((await TargetAsync(GroupLevels.User)).Id, null) < 300);
        }

        Assert.Null(await pages[3](caller.Id!.Value));

        async Task<User> TargetAsync(int level)
        {
            var user = await _test.AddUserAsync("target" + ++n, level);
            using var _2 = await _test.SignedInClientAsync(user);
            return user;
        }

        Task<bool> AsBeforeAsync(User user) => _test.WithDbAsync(async db =>
            await db.Users.AnyAsync(u => u.Id == user.Id && u.GroupId == user.GroupId && !u.Locked && !u.Disabled, Ct) &&
            await db.Sessions.AnyAsync(s => s.UserId == user.Id && !s.Revoked, Ct));

        static async Task<HttpStatusCode> CompatDeleteAsync(HttpClient client, int id, string? password)
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"/api/v2/users/{id}", UriKind.Relative))
            {
                Content = password is null ? null : JsonContent.Create(new { current_password = password }),
            };
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task While_a_second_step_is_asked_for_the_api_sends_a_promotion_to_the_page()
    {
        var (_, _, client) = await SignedInAsync(Password);
        using var _1 = client;
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);

        var (status, body) = await AdminApiAsync(client, HttpMethod.Patch, $"/users/{kid.Id}", new { group = "Admin", currentPassword = Password });
        Assert.Equal((HttpStatusCode.Forbidden, "auth.confirm-on-page"), (status, body.GetProperty("code").GetString()));

        // Also when the group new accounts start in is Co-Admin.
        await _test.WithDbAsync(db => db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDefault, g => g.Id == GroupLevels.CoAdmin), Ct));
        var carol = new { username = "carol", password = Next, email = "carol@example.test" };
        (status, body) = await AdminApiAsync(client, HttpMethod.Post, "/users", carol);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.confirm-on-page"), (status, body.GetProperty("code").GetString()));
        await SaveAsync(Confirmed.EveryTime(false));
        (status, body) = await AdminApiAsync(client, HttpMethod.Post, "/users", carol);
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), (status, body.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Created,
            (await AdminApiAsync(client, HttpMethod.Post, "/users", new { carol.username, carol.password, carol.email, currentPassword = Password })).Status);
    }

    [Fact]
    public async Task A_retried_reset_can_add_the_password_and_nothing_of_it_is_stored()
    {
        var (_, _, client) = await SignedInAsync(Password);
        using var _1 = client;
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var path = $"/users/{other.Id}/reset-2fa";

        Assert.Equal(HttpStatusCode.Forbidden, (await AdminApiAsync(client, HttpMethod.Post, path, null, "key-1")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AdminApiAsync(client, HttpMethod.Post, path, new { currentPassword = Password }, "key-1")).Status);
        // Another body under the same key is the same request: the stored hash says nothing about the body.
        Assert.Equal(HttpStatusCode.NoContent, (await AdminApiAsync(client, HttpMethod.Post, path, new { currentPassword = "other" }, "key-1")).Status);
    }

    [Fact]
    public async Task The_other_reset_route_and_the_compatible_api_ask_too()
    {
        await SaveAsync(Confirmed.EveryTime(false));
        var (_, _, client) = await SignedInAsync(Password);
        using var _1 = client;
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var kid = await _test.AddUserAsync("kid", GroupLevels.User);
        var security = new Uri("/account/security", UriKind.Relative);

        var reset = new Uri(TwoFactorReset.PathFor(other.Id), UriKind.Relative);
        using var refused = await SigninFixture.PostFormAsync(client, "203.0.113.8", reset, await client.GetStringAsync(security, Ct), "unused");
        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.8", reset, await client.GetStringAsync(security, Ct), "unused", ("current_password", Password));
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.NoContent), (refused.StatusCode, done.StatusCode));

        (int Id, Func<string?, object> Body)[] calls =
        [
            (other.Id, p => new { password = Next, current_password = p }),
            (other.Id, p => new { username = "bobby", current_password = p }),
            (other.Id, p => new { email = "bob2@example.test", current_password = p }),
            (kid.Id, p => new { group_id = GroupLevels.CoAdmin, current_password = p }),
        ];
        foreach (var (id, body) in calls)
        {
            var before = await StateAsync();
            Assert.Equal(HttpStatusCode.Forbidden, await CompatAsync(client, id, body(null)));
            Assert.Equal(HttpStatusCode.Forbidden, await CompatAsync(client, id, body("wrong-password")));
            Assert.Equal(before, await StateAsync());
            Assert.Equal(HttpStatusCode.OK, await CompatAsync(client, id, body(Password)));
            Assert.NotEqual(before, await StateAsync());
        }

        var plain = await _test.AddUserAsync("plain", GroupLevels.User);
        Assert.Equal(HttpStatusCode.OK, await CompatAsync(client, plain.Id, new { password = Next, email = "plain2@example.test" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_is_made_widened_and_extended_once_you_confirm_and_narrowed_or_revoked_without(bool required)
    {
        await SaveAsync(Confirmed.EveryTime(required));
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;

        Assert.Equal(Needed, (await TokenAsync(caller, AgentScopes.Read)).Error?.Code);
        Assert.Null(await GivePasswordAsync(client, Password));
        var (created, error) = await TokenAsync(caller, AgentScopes.Read);
        Assert.Null(error);
        var id = created!.Id;

        Assert.Equal("token.update-needs-2fa", (await UpdateTokenAsync(caller, id, AgentScopes.Read, AgentScopes.ConfigPlan))?.Code);
        Assert.Null(await GivePasswordAsync(client, Password));
        Assert.Null(await UpdateTokenAsync(caller, id, AgentScopes.Read, AgentScopes.ConfigPlan));
        Assert.Null(await UpdateTokenAsync(caller, id, AgentScopes.Read));

        Assert.Equal(Needed, (await OnPageAsync(caller, call => ApiTokensAdmin.ExtendAsync(call, id, 90, null, Ct)))?.Code);
        Assert.Null(await GivePasswordAsync(client, Password));
        Assert.Null(await OnPageAsync(caller, call => ApiTokensAdmin.ExtendAsync(call, id, 90, null, Ct)));

        // The strongest ones take a second step while one is asked for, and never nothing.
        Assert.Equal("token.high-needs-2fa", (await TokenAsync(caller, AgentScopes.AdminHigh)).Error?.Code);
        Assert.Null(await GivePasswordAsync(client, Password));
        Assert.Equal(required ? "token.high-needs-2fa" : null, (await TokenAsync(caller, AgentScopes.AdminHigh)).Error?.Code);

        Assert.Null(await OnPageAsync(caller, call => ApiTokensAdmin.RevokeAsync(call, id, null, Ct)));
    }

    private async Task<(User Admin, CurrentUser Caller, HttpClient Client)> SignedInAsync(string? password)
    {
        var admin = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test", password is null ? null : u => u.PasswordHash = UserRules.HashPassword(u, password));
        var client = await _test.SignedInClientAsync(admin);
        return (admin, await CallerAsync(admin), client);
    }

    // Linked the day before, and signed in there with a second step HomePort trusts, or without.
    private async Task<(User Admin, CurrentUser Caller, HttpClient Client)> SignedInWithProviderAsync(bool trusted)
    {
        await _test.ConfigureAsync(provider: p => p.TrustProviderTwoFactor = trusted);
        var admin = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = admin.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync(Ct);
            return await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct);
        });
        _test.Idp.Claims["amr"] = trusted ? new[] { "pwd", "mfa" } : ["pwd"];
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var client = _test.Client();
        using var signedIn = await _test.SignInAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        return (admin, await CallerAsync(admin), client);
    }

    private async Task<CurrentUser> CallerAsync(User user) =>
        new(user.Id, user.Username, user.GroupId, await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct)));

    // As if they signed in that long ago.
    private Task<int> AgeAsync(int minutes)
    {
        var at = DateTime.UtcNow.AddMinutes(-minutes);
        return _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.AuthTime, x => x.AuthTime == null ? null : at).SetProperty(x => x.Created, at)
            .SetProperty(x => x.ConfirmedAt, x => x.ConfirmedAt == null ? null : at), Ct));
    }

    private async Task SaveAsync(StepUpSettings settings)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, settings, Ct);
    }

    [Theory]
    [InlineData(GroupLevels.Admin, false)]
    [InlineData(GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.User, true)]
    public async Task The_organizr_api_key_only_changes_an_ordinary_users_sign_in_details(int group, bool allowed)
    {
        await _test.AddUserAsync("alice", GroupLevels.Admin);
        var target = await _test.AddUserAsync("bob", group);
        string key;
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            key = await scope.ServiceProvider.GetRequiredService<HomePort.Web.Auth.CompatKeys>().GenerateApiKeyAsync(Ct);
        }

        using var client = _test.App.CreateClient();
        async Task<HttpStatusCode> PutAsync(object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/users/{target.Id}", UriKind.Relative)) { Content = JsonContent.Create(body) };
            request.Headers.Add("Token", key);
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        // The same values again, and anything else, go through for everybody.
        Assert.Equal(HttpStatusCode.OK, await PutAsync(new { username = target.Username, image = "plugins/images/tabs/new.png" }));
        foreach (var body in new object[] { new { username = "bobby" }, new { email = "bob2@example.test" }, new { password = Next }, new { username = "robert", group_id = GroupLevels.User } })
        {
            var before = await StateAsync();
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await PutAsync(body));
            Assert.Equal(allowed, before != await StateAsync());
        }
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, true)]
    [InlineData(GroupLevels.User, false)]
    public async Task The_users_menu_lets_an_admin_back_in_only_once_you_confirm_its_you(int level, bool asks)
    {
        await SaveAsync(Confirmed.EveryTime(false));
        var (admin, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var target = await _test.AddUserAsync("bob", level, change: u => (u.Locked, u.Disabled) = (true, true));
        await using var open = await AdminPageRefreshTests.OpenPage<UsersPage>.RenderAsync(_test.App.Services, admin, caller.SessionId!);
        var (asked, questions) = (0, 0);
        // Says yes to the menu's own question, and closes the box that asks who you are.
        open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += dialog =>
        {
            var box = ++questions > 1;
            asked += box ? 1 : 0;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            dialog.Dismiss(box ? DialogResult.Cancel() : DialogResult.Ok(true));
            return Task.CompletedTask;
        };
        async Task ChooseAsync(UserAction action) => await open.RunAsync(async page =>
        {
            questions = 0;
            var item = UserMenu.For(new UserMenuFacts("bob", false, true, true, true, false, false, false, false, IsAdmin: level <= GroupLevels.CoAdmin, Locked: true, Blocked: true)).Single(i => i.Action == action);
            await page.RunAsync(target, item);
            return null;
        });
        Task<(bool, bool)> StandingAsync() => _test.WithDbAsync(async db => await db.Users.Where(u => u.Id == target.Id).Select(u => new ValueTuple<bool, bool>(u.Locked, u.Disabled)).SingleAsync(Ct));

        await ChooseAsync(UserAction.Unlock);
        await ChooseAsync(UserAction.Unblock);
        Assert.Equal((asks ? 2 : 0, (asks, asks)), (asked, await StandingAsync()));
        if (!asks)
        {
            return;
        }

        foreach (var action in new[] { UserAction.Unlock, UserAction.Unblock })
        {
            Assert.Null(await GivePasswordAsync(client, Password));
            await ChooseAsync(action);
        }

        Assert.Equal((2, (false, false)), (asked, await StandingAsync()));
    }

    [Theory]
    [InlineData("menu", false)]
    [InlineData("dialog", false)]
    [InlineData("api", false)]
    [InlineData("menu", true)]
    [InlineData("dialog", true)]
    [InlineData("api", true)]
    public async Task Enabling_an_account_ends_the_sessions_and_tokens_it_still_had(string by, bool byShip)
    {
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        var bob = await _test.AddUserAsync("bob", GroupLevels.User);
        using var old = await _test.SignedInClientAsync(bob);
        // Disabled, with a session and a token that are still there. Another token had ended already.
        var ended = DateTime.UtcNow.AddDays(-2);
        await _test.WithDbAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "script", TokenHash = ApiToken.HashOf(ApiTokenRules.Generate()), Scopes = "read", UserId = bob.Id, Created = ended, Expires = DateTime.UtcNow.AddDays(1) });
            db.ApiTokens.Add(new ApiToken { Name = "ended", TokenHash = ApiToken.HashOf(ApiTokenRules.Generate()), Scopes = "read", UserId = bob.Id, Created = ended, Expires = ended.AddDays(1) });
            if (byShip)
            {
                db.ShipAccounts.Add(new ShipAccount { UserId = bob.Id, BlockedReason = ShipReasons.Disabled });
            }

            await db.SaveChangesAsync(Ct);
            return await db.Users.Where(u => u.Id == bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true), Ct);
        });

        if (by == "api")
        {
            Assert.Equal(HttpStatusCode.OK, (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{bob.Id}", new { disabled = false })).Status);
        }
        else
        {
            Assert.Null(by == "dialog" ? await EditAsync(caller, bob.Id, f => f.Disabled = false)
                : await AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, (services, current) => UserFormSave.LetInAsync(services, current, bob.Id, unlock: false, TimeProvider.System, Ct)));
        }

        Assert.Equal((false, 0), await _test.WithDbAsync(async db => (await db.Users.Where(u => u.Id == bob.Id).Select(u => u.Disabled).SingleAsync(Ct), await db.Sessions.CountAsync(s => s.UserId == bob.Id && !s.Revoked, Ct))));
        // When SHIP had disabled them, their tokens were only paused.
        Assert.Equal(byShip ? [] : ["ended", "script"], await _test.WithDbAsync(db => db.ApiTokens.Where(t => t.UserId == bob.Id && t.Revoked != null).OrderBy(t => t.Name).Select(t => t.Name).ToListAsync(Ct)));
        Assert.EndsWith(byShip ? "disabled, 1 session(s) ended" : "disabled, 1 session(s) ended, 1 API token(s) revoked",
            await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "user.update").OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Ct)), StringComparison.Ordinal);
        using var page = await old.GetAsync(new Uri("/account", UriKind.Relative), Ct);
        Assert.NotEqual(HttpStatusCode.OK, page.StatusCode);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("api")]
    public async Task Disabling_an_account_ends_its_sessions_and_tokens_for_good(string by)
    {
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        Assert.Null(await GivePasswordAsync(client, Password));
        var bob = await _test.AddUserAsync("bob", GroupLevels.Admin);
        using var first = await _test.SignedInClientAsync(bob);
        using var second = await _test.SignedInClientAsync(bob);
        using var script = _test.App.CreateClient();
        var token = ApiTokenRules.Generate();
        script.DefaultRequestHeaders.Authorization = new("Bearer", token);
        await _test.WithDbAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "script", TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format([AgentScopes.Read, AgentScopes.Users]), UserId = bob.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            return await db.SaveChangesAsync(Ct);
        });
        // One that has ended: it's revoked as well, but not counted.
        using var late = _test.App.CreateClient();
        var lateToken = ApiTokenRules.Generate();
        late.DefaultRequestHeaders.Authorization = new("Bearer", lateToken);
        await EndsAsync(DateTime.UtcNow.AddDays(-1));
        HttpClient[] theirs = [first, second, script];
        foreach (var one in theirs)
        {
            Assert.Equal(HttpStatusCode.OK, await OpenAsync(one));
        }

        await SetAsync(true);
        // One entry says it all.
        Assert.EndsWith("disabled, 2 session(s) ended, 1 API token(s) revoked", await LastChangeAsync(), StringComparison.Ordinal);
        await SetAsync(false);

        // Enabled again, and nothing of theirs came back.
        Assert.EndsWith("disabled", await LastChangeAsync(), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Users.Where(u => u.Id == bob.Id).Select(u => u.Disabled).SingleAsync(Ct)));
        foreach (var one in theirs)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(one));
        }

        // Also when its end is later after all.
        await EndsAsync(DateTime.UtcNow.AddDays(1));
        Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(late));
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));

        Task EndsAsync(DateTime ends) => _test.WithDbAsync(async db =>
        {
            var hash = ApiToken.HashOf(lateToken);
            if (await db.ApiTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, Ct) is not { } row)
            {
                db.ApiTokens.Add(row = new ApiToken { Name = "late", TokenHash = hash, Scopes = ApiTokenScopes.Format([AgentScopes.Read, AgentScopes.Users]), UserId = bob.Id, Created = DateTime.UtcNow.AddDays(-2) });
            }

            row.Expires = ends;
            return await db.SaveChangesAsync(Ct);
        });

        async Task SetAsync(bool disabled)
        {
            if (by == "api")
            {
                Assert.Equal(HttpStatusCode.OK, (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{bob.Id}", new { disabled, currentPassword = Password })).Status);
            }
            else
            {
                Assert.Null(await EditAsync(caller, bob.Id, f => f.Disabled = disabled));
            }
        }

        static async Task<HttpStatusCode> OpenAsync(HttpClient client)
        {
            using var response = await client.GetAsync(new Uri("/api/admin/v1/users", UriKind.Relative), Ct);
            return response.StatusCode;
        }

        async Task<string> LastChangeAsync() =>
            (await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "user.update").OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Ct)))!;
    }

    [Theory]
    [InlineData("page")]
    [InlineData("menu")]
    [InlineData("api")]
    [InlineData("compat")]
    public async Task Locking_ends_the_sessions_and_unlocking_brings_none_back(string by)
    {
        var (_, caller, client) = await SignedInAsync(Password);
        using var _1 = client;
        Assert.Null(await GivePasswordAsync(client, Password));
        var bob = await _test.AddUserAsync("bob", GroupLevels.Admin);
        var ann = await _test.AddUserAsync("ann", GroupLevels.Admin);
        using var bobs = await _test.SignedInClientAsync(bob);
        using var anns = await _test.SignedInClientAsync(ann);
        using var script = _test.App.CreateClient();
        var token = ApiTokenRules.Generate();
        script.DefaultRequestHeaders.Authorization = new("Bearer", token);
        await _test.WithDbAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "script", TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format([AgentScopes.Read, AgentScopes.Users]), UserId = bob.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
            return await db.SaveChangesAsync(Ct);
        });
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(script));

        // The menu only unlocks.
        await SetAsync(bob.Id, true, by == "menu" ? "page" : by);
        Assert.EndsWith("locked, 1 session(s) ended", await LastChangeAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await LeftAsync(bob.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(script));
        await SetAsync(bob.Id, false, by);
        Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(bobs));
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(script));

        // Any session that is still there ends on the way back.
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == ann.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Locked, true), Ct));
        Assert.Equal(1, await LeftAsync(ann.Id));
        await SetAsync(ann.Id, false, by);
        Assert.EndsWith("locked, 1 session(s) ended", await LastChangeAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(anns));

        // Nothing turned, so nobody is signed out.
        using var again = await _test.SignedInClientAsync(ann);
        await SetAsync(ann.Id, false, by);
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(again));

        async Task SetAsync(int id, bool locked, string way)
        {
            switch (way)
            {
                case "api":
                    Assert.Equal(HttpStatusCode.OK, (await AdminApiAsync(client, HttpMethod.Patch, $"/users/{id}", new { locked, currentPassword = Password })).Status);
                    break;
                case "compat":
                    Assert.Equal(HttpStatusCode.OK, await CompatAsync(client, id, new { locked = locked ? "1" : "0", current_password = Password }));
                    break;
                case "menu":
                    Assert.Null(await AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, (services, current) => UserFormSave.LetInAsync(services, current, id, unlock: true, TimeProvider.System, Ct)));
                    break;
                default:
                    Assert.Null(await EditAsync(caller, id, f => f.Locked = locked));
                    break;
            }
        }

        Task<int> LeftAsync(int id) => _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == id && !s.Revoked, Ct));

        static async Task<HttpStatusCode> OpenAsync(HttpClient client)
        {
            using var response = await client.GetAsync(new Uri("/api/admin/v1/users", UriKind.Relative), Ct);
            return response.StatusCode;
        }

        async Task<string> LastChangeAsync() =>
            (await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "user.update").OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Ct)))!;
    }

    // Asks also when nothing else does.
    private Task<AdminError?> LoosenAsync(CurrentUser caller) =>
        OnPageAsync(caller, call => StepUpAdmin.SaveAsync(call, new StepUpSettings { Ask = false, Required = false }, null, Ct));

    private Task<string?> SaveProviderAsync(CurrentUser caller, string clientId) =>
        OidcAdminActions.SaveProviderAsync(_test.Scopes, caller, "keycloak",
            new OidcProviderSettings { Enabled = true, ClientId = clientId, DiscoveryUrl = FakeIdp.DiscoveryUrl }, "synthetic", new Confirmation(null), Ct);

    private async Task<string> GiveCodeAsync(User user)
    {
        var secret = Totp.NewSecret();
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), secret, Ct);
        return secret;
    }

    // "Confirm with your password": null once it goes on, else the page.
    private static async Task<string?> GivePasswordAsync(HttpClient client, string password)
    {
        var page = new Uri("/account/confirm", UriKind.Relative);
        using var given = await SigninFixture.PostFormAsync(client, "203.0.113.8", page, await client.GetStringAsync(page, Ct), "confirm-you", ("Password", password));
        if (given.StatusCode != HttpStatusCode.Redirect)
        {
            return WebUtility.HtmlDecode(await given.Content.ReadAsStringAsync(Ct));
        }

        Assert.EndsWith("/oidc/confirmed?confirm=ok", given.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Contains("confirm-done", await client.GetStringAsync(given.Headers.Location, Ct), StringComparison.Ordinal);
        return null;
    }

    private async Task<string?> ConfirmAsync(HttpClient client)
    {
        using var start = await client.GetAsync(new Uri($"/oidc/keycloak/confirm?signins=1&rd={Uri.EscapeDataString(OidcConfirm.DoneUrl("", "keycloak", "aa"))}", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;
        _test.Idp.Claims = FakeIdp.Person("sub-alice", "alice", null);
        using var back = await client.GetAsync(
            new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);
        return QueryHelpers.ParseQuery(back.Headers.Location!.OriginalString.Split('?', '#')[1])[OidcConfirm.ResultParameter].ToString();
    }

    // The accounts as saved, to see whether anything changed.
    private Task<string> StateAsync() => _test.WithDbAsync(async db => string.Join('\n',
        (await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(Ct)).Select(u => $"{u.Id} {u.Username} {u.Email} {u.OtherEmails} {u.GroupId} {u.PasswordHash} {u.SecurityStamp}")));

    private async Task<T> OnPageAsync<T>(CurrentUser caller, Func<AdminCall, Task<T>> action)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await action(AdminCall.ForPage(scope.ServiceProvider, caller));
    }

    private Task<AdminError?> SetPasswordAsync(CurrentUser caller, int id, string? code = null) =>
        OnPageAsync(caller, call => UserFormSave.GuardAdminAsync(call.Services, caller, id, code, () => UserFormSave.SetPasswordAsync(call.Db, caller, id, Next, TimeProvider.System, Ct), Ct));

    private Task<AdminError?> ResetAsync(CurrentUser caller, int id, string? code = null) =>
        OnPageAsync(caller, call => UserFormSave.GuardAdminAsync(call.Services, caller, id, code, () => UserSignIns.ResetTwoFactorAsync(call.Services, caller, id, Ct), Ct));

    private Task<AdminError?> EditAsync(CurrentUser caller, int id, Action<UserForm> change) =>
        HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, async (services, current) =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var form = UserForm.From(await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));
            change(form);
            return await UserFormSave.GuardAsync(services, current, id, form, () => UserFormSave.UpdateAsync(
                db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), current, id, form, TimeProvider.System, Ct), Ct);
        });

    private Task<AdminError?> AddAdminAsync(CurrentUser caller) =>
        OnPageAsync(caller, call =>
        {
            var form = new UserForm { Username = "carol", Email = "carol@example.test", Password = Next, GroupId = GroupLevels.Admin };
            return UserFormSave.GuardAsync(call.Services, caller, null, form, () => UserFormSave.CreateAsync(call.Db, caller, form, TimeProvider.System, 8, Ct), Ct);
        });

    private Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> TokenAsync(CurrentUser caller, params string[] scopes) =>
        OnPageAsync(caller, call => ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest("script " + Guid.NewGuid().ToString("N")[..6], 1, scopes), Ct));

    private Task<AdminError?> UpdateTokenAsync(CurrentUser caller, int id, params string[] scopes) =>
        OnPageAsync(caller, call => ApiTokensAdmin.UpdateAsync(call, id, scopes, null, null, Ct));

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AdminApiAsync(HttpClient client, HttpMethod method, string path, object? body, string? key = null)
    {
        using var request = new HttpRequestMessage(method, new Uri("/api/admin/v1" + path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("RequestVerificationToken", FormKey().Match(await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct)).Groups[1].Value);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static async Task<HttpStatusCode> CompatAsync(HttpClient client, int id, object body)
    {
        using var response = await client.PutAsJsonAsync(new Uri($"/api/v2/users/{id}", UriKind.Relative), body, Ct);
        return response.StatusCode;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"")]
    private static partial Regex FormKey();
}
