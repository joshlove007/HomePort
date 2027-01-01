using System.Net;
using System.Text.Json;
using HomePort.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

public sealed class UsersCompatTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public UsersCompatTests(HomePortFactory factory) => _factory = factory;

    private async Task<(User User, HttpClient Client)> SignInAsync(int groupId, string prefix = "u")
    {
        var user = await _factory.AddUserAsync(Unique(prefix), groupId);
        return (user, await _factory.SignedInClientAsync(user));
    }

    [Fact]
    public async Task List_and_get_never_return_secrets()
    {
        var (_, client) = await SignInAsync(GroupLevels.CoAdmin);
        using var disposeFirst = client;
        var other = await _factory.AddUserAsync(Unique("o<b>"), GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            var row = await db.Users.FindAsync(other.Id);
            row!.PasswordHash = "secret-hash";
            await db.SaveChangesAsync();
        });

        var list = await GetAsync(client, "/api/v2/users");
        var withGroups = await GetAsync(client, "/api/v2/users?includeGroups");
        var one = await GetAsync(client, $"/api/v2/users/{other.Id}");
        var missing = await GetAsync(client, "/api/v2/users/999999");

        list.AssertSuccess(null);
        Assert.Equal(JsonValueKind.Array, list.Data.ValueKind);
        var ids = list.Data.EnumerateArray().Select(u => u.GetProperty("id").GetInt32()).ToList();
        Assert.Contains(other.Id, ids);
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(one.Data.GetRawText(), list.Data.EnumerateArray().Single(u => u.GetProperty("id").GetInt32() == other.Id).GetRawText());
        Assert.True(withGroups.Data.TryGetProperty("groups", out _));
        Assert.Equal(JsonValueKind.Array, withGroups.Data.GetProperty("users").ValueKind);
        Assert.Equal(
            ["id", "username", "email", "group", "group_id", "locked", "image", "register_date", "auth_service"],
            one.Data.EnumerateObject().Select(p => p.Name));
        Assert.Equal(other.Username.Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal), one.Data.GetProperty("username").GetString());
        Assert.Equal("User", one.Data.GetProperty("group").GetString());
        Assert.DoesNotContain("secret-hash", list.Data.GetRawText(), StringComparison.Ordinal);
        missing.AssertSuccess(null);
        Assert.Equal(JsonValueKind.Null, missing.Data.ValueKind);
    }

    [Fact]
    public async Task Create_checks_fields_and_makes_a_local_user_in_the_default_group()
    {
        var (_, client) = await SignInAsync(GroupLevels.CoAdmin);
        using var disposeFirst = client;
        var name = Unique("new");
        var email = $"{name}@example.test";

        (await PostAsync(client, "/api/v2/users", new { password = "pw", email })).AssertError(HttpStatusCode.Conflict, "Username was not supplied");
        (await PostAsync(client, "/api/v2/users", new { username = name, email })).AssertError(HttpStatusCode.Conflict, "Password was not supplied");
        (await PostAsync(client, "/api/v2/users", new { username = name, password = "pw" })).AssertError(HttpStatusCode.Conflict, "Email was set not supplied");
        var invalid = await PostAsync(client, "/api/v2/users", new { username = name, password = "pw", email = "not-an-email" });
        invalid.AssertError(HttpStatusCode.Conflict, "Email is not a valid email");
        Assert.Equal("not-an-email", invalid.Data.GetProperty("email").GetString());
        (await PostAsync(client, "/api/v2/users", new { username = new string('x', 51), password = "pw", email })).AssertError(HttpStatusCode.Conflict, "String is over limit of: 50");

        (await PostAsync(client, "/api/v2/users", new { username = name, password = "a-good-password", email })).AssertSuccess("User created");
        (await PostAsync(client, "/api/v2/users", new { username = email.ToUpperInvariant(), password = "pw", email = "other@example.test" }))
            .AssertError(HttpStatusCode.Conflict, $"Username: {email.ToUpperInvariant()} or Email: other@example.test is already taken");

        var user = await _factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == name));
        Assert.Equal((GroupLevels.User, "local", email), (user.GroupId, user.AuthSource, user.Email));
        Assert.Contains(await _factory.AuditAsync("user.create"), a => a.Detail == $"User {user.Id} '{name}'; in group {GroupLevels.User}");
        Assert.StartsWith("https://www.gravatar.com/avatar/", user.Image, StringComparison.Ordinal);
        Assert.Equal(PasswordVerificationResult.Success, new PasswordHasher<User>().VerifyHashedPassword(user, user.PasswordHash!, "a-good-password"));
    }

    [Theory]
    [InlineData("ux user!")]
    [InlineData("-dash")]
    [InlineData("x")]
    [InlineData("someone@example.test")]
    [InlineData("Guest")]
    [InlineData("Ren\u00e9")]
    public async Task A_new_user_name_follows_the_rule_and_nothing_is_saved(string name)
    {
        var (_, client) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = client;
        var target = await _factory.AddUserAsync(Unique("t"), GroupLevels.User);

        var added = await PostAsync(client, "/api/v2/users", new { username = name, password = "a-good-password", email = $"{Unique("n")}@example.test" });
        var renamed = await PutAsync(client, $"/api/v2/users/{target.Id}", new { username = name });

        Assert.Equal((HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity), (added.Status, renamed.Status));
        Assert.False(await _factory.QueryAsync(db => db.Users.AnyAsync(u => u.Username == name)));
    }

    /// <summary>Names from before the rule, a directory or an import keep working: same name, other fields, other capitals.</summary>
    [Theory]
    [InlineData("old name!", "Old Name!")]
    [InlineData("\u00c4nne M\u00fcller", "\u00e4nne m\u00fcller")]
    public async Task An_account_with_an_older_name_stays_editable(string name, string otherCapitals)
    {
        var (_, client) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = client;
        var target = await _factory.AddUserAsync(name, GroupLevels.User);

        (await PutAsync(client, $"/api/v2/users/{target.Id}", new { username = name, email = $"{Unique("old")}@example.test" })).AssertSuccess("User info updated");
        (await PutAsync(client, $"/api/v2/users/{target.Id}", new { username = otherCapitals })).AssertSuccess("User info updated");

        Assert.Equal(otherCapitals, await _factory.QueryAsync(db => db.Users.Where(u => u.Id == target.Id).Select(u => u.Username).SingleAsync()));
    }

    [Fact]
    public async Task Nobody_gets_the_guest_address_forward_auth_reports_for_stale_cookies()
    {
        var (_, client) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = client;
        var target = await _factory.AddUserAsync(Unique("t"), GroupLevels.User);

        (await PostAsync(client, "/api/v2/users", new { username = Unique("g"), password = "a-good-password", email = "Guest@Guest.COM" }))
            .AssertError(HttpStatusCode.Conflict, "Email: Guest@Guest.COM is reserved");
        (await PutAsync(client, $"/api/v2/users/{target.Id}", new { email = "guest@guest.com" }))
            .AssertError(HttpStatusCode.Conflict, "Email: guest@guest.com is reserved");

        Assert.NotEqual("guest@guest.com", await _factory.QueryAsync(db => db.Users.Where(u => u.Id == target.Id).Select(u => u.Email).SingleAsync()));
    }

    [Fact]
    public async Task Empty_group_id_is_refused()
    {
        var (_, client) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = client;
        var target = await _factory.AddUserAsync(Unique("t"), GroupLevels.User);

        (await PutAsync(client, $"/api/v2/users/{target.Id}", new { group_id = "" })).AssertError(HttpStatusCode.UnprocessableEntity, "group_id is invalid");

        Assert.Equal(GroupLevels.User, await GroupOfAsync(target.Id));
    }

    [Fact]
    public async Task Only_admins_make_admins()
    {
        var (_, coAdmin) = await SignInAsync(GroupLevels.CoAdmin);
        var (_, admin) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = coAdmin;
        using var disposeSecond = admin;
        var target = await _factory.AddUserAsync(Unique("t"), GroupLevels.User);

        (await PutAsync(coAdmin, $"/api/v2/users/{target.Id}", new { group_id = 0 })).AssertError(HttpStatusCode.Unauthorized, "Only admins can make others admins");
        (await PutAsync(coAdmin, $"/api/v2/users/{target.Id}", new { group_id = 3 })).AssertSuccess("User info updated");
        (await PutAsync(coAdmin, $"/api/v2/users/{target.Id}", new { group_id = 77 })).AssertError(HttpStatusCode.NotFound, "group_id does not exist");
        Assert.Equal(GroupLevels.PowerUser, await GroupOfAsync(target.Id));

        // A person makes admins on the Users page, where they confirm it's them (issue #257).
        (await PutAsync(admin, $"/api/v2/users/{target.Id}", new { group_id = 0 })).AssertError(HttpStatusCode.Forbidden, HomePort.Web.Users.UserFormSave.PromoteOnUsersPage);
        Assert.Equal(GroupLevels.PowerUser, await GroupOfAsync(target.Id));
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == target.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin)));
        (await PutAsync(coAdmin, $"/api/v2/users/{target.Id}", new { email = "x@example.test" })).AssertError(HttpStatusCode.Unauthorized, "Cannot update admin unless you are admin");
    }

    [Fact]
    public async Task Nobody_changes_their_own_group()
    {
        var (user, userClient) = await SignInAsync(GroupLevels.User);
        var (coAdmin, coAdminClient) = await SignInAsync(GroupLevels.CoAdmin);
        var (admin, adminClient) = await SignInAsync(GroupLevels.Admin);
        using var disposeFirst = userClient;
        using var disposeSecond = coAdminClient;
        using var disposeThird = adminClient;

        (await PutAsync(userClient, $"/api/v2/users/{user.Id}", new { group_id = 2 })).AssertError(HttpStatusCode.Unauthorized, "Cannot change your own group_id");
        (await PutAsync(userClient, $"/api/v2/users/{coAdmin.Id}", new { email = "x@example.test" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await PutAsync(coAdminClient, $"/api/v2/users/{coAdmin.Id}", new { group_id = 0 })).AssertError(HttpStatusCode.Unauthorized, "Only admins can make others admins");
        (await PutAsync(coAdminClient, $"/api/v2/users/{coAdmin.Id}", new { group_id = 4 })).AssertError(HttpStatusCode.Unauthorized, "Cannot change your own group_id");
        // An admin editing themself stays an admin, as in Organizr.
        (await PutAsync(adminClient, $"/api/v2/users/{admin.Id}", new { group_id = 4 })).AssertSuccess("User info updated");

        Assert.Equal(GroupLevels.User, await GroupOfAsync(user.Id));
        Assert.Equal(GroupLevels.CoAdmin, await GroupOfAsync(coAdmin.Id));
        Assert.Equal(GroupLevels.Admin, await GroupOfAsync(admin.Id));
    }

    [Fact]
    public async Task Update_field_rules()
    {
        var user = await AddUserWithPasswordAsync("old-password-1");
        using var client = await _factory.SignedInClientAsync(user);
        var other = await _factory.AddUserAsync(Unique("other"), GroupLevels.User);

        (await PutAsync(client, "/api/v2/users/999999", new { email = "x@example.test" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { username = "" })).AssertError(HttpStatusCode.Conflict, "Username was set but empty");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { username = other.Username })).AssertError(HttpStatusCode.Conflict, $"Username: {other.Username} is already taken");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { email = "bad" })).AssertError(HttpStatusCode.Conflict, "Email is not a valid email");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { password = "" })).AssertError(HttpStatusCode.Conflict, "Password was set but empty");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { register_date = "2020-01-01" })).AssertError(HttpStatusCode.Conflict, "Cannot update register date");
        (await PutAsync(client, $"/api/v2/users/{user.Id}", new { email = $"{user.Username}@example.test", password = "new-password", current_password = "old-password-1" })).AssertSuccess("User info updated");

        var audit = Assert.Single(await _factory.AuditAsync("user.update"), a => a.UserId == user.Id);
        Assert.Equal($"User {user.Id} '{user.Username}': email, password", audit.Detail);
        Assert.DoesNotContain("new-password", audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_404s_for_unknown_users()
    {
        var (_, client) = await SignInAsync(GroupLevels.CoAdmin);
        using var disposeFirst = client;

        (await PutAsync(client, "/api/v2/users/999999", new { email = "x@example.test" })).AssertError(HttpStatusCode.NotFound, "User was not found");
        (await DeleteAsync(client, "/api/v2/users/999999")).AssertError(HttpStatusCode.NotFound, "id not found");
    }

    [Fact]
    public async Task Delete_guards_and_removes_sessions()
    {
        var (coAdmin, coAdminClient) = await SignInAsync(GroupLevels.CoAdmin);
        using var disposeFirst = coAdminClient;
        var admin = await _factory.AddUserAsync(Unique("adm"), GroupLevels.Admin);
        var (target, targetClient) = await SignInAsync(GroupLevels.User);
        using var disposeSecond = targetClient;

        (await DeleteAsync(coAdminClient, $"/api/v2/users/{coAdmin.Id}")).AssertError(HttpStatusCode.Conflict, "Cannot delete your own user");
        (await DeleteAsync(coAdminClient, $"/api/v2/users/{admin.Id}")).AssertError(HttpStatusCode.Unauthorized, "Cannot delete admin unless you are admin");
        (await DeleteAsync(coAdminClient, $"/api/v2/users/{target.Id}")).AssertSuccess(null, HttpStatusCode.NoContent);

        Assert.False(await _factory.QueryAsync(db => db.Sessions.AnyAsync(s => s.UserId == target.Id)));
        (await PutAsync(targetClient, $"/api/v2/users/{target.Id}", new { image = "x" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task Groups_crud_follows_the_contract()
    {
        var (_, client) = await SignInAsync(GroupLevels.CoAdmin);
        using var disposeFirst = client;
        var name = Unique("Family");

        (await PostAsync(client, "/api/v2/groups", new { image = "i" })).AssertError(HttpStatusCode.UnprocessableEntity, "Group name was not supplied");
        (await PostAsync(client, "/api/v2/groups", new { group = name })).AssertError(HttpStatusCode.UnprocessableEntity, "Group image was not supplied");
        (await PostAsync(client, "/api/v2/groups", new { group = "admin", image = "i" })).AssertError(HttpStatusCode.Conflict, "Group name: admin is already taken");
        var expectedId = await _factory.QueryAsync(db => db.Groups.Where(g => g.Id != 999).MaxAsync(g => g.Id)) + 1;
        (await PostAsync(client, "/api/v2/groups", new { group = name, image = "i", group_id = 3, @default = true })).AssertSuccess("Group added");

        var group = await GetAsync(client, $"/api/v2/groups/{expectedId}");
        Assert.Equal(name, group.Data.GetProperty("group").GetString());
        Assert.Equal(1, group.Data.GetProperty("default").GetInt32());
        Assert.Single(await _factory.QueryAsync(db => db.Groups.Where(g => g.IsDefault).ToListAsync()));
        Assert.Equal(JsonValueKind.Null, (await GetAsync(client, "/api/v2/groups/555")).Data.ValueKind);
        Assert.True((await GetAsync(client, "/api/v2/groups?includeUsers")).Data.TryGetProperty("users", out _));

        (await PutAsync(client, "/api/v2/groups/555", new { group = "x" })).AssertError(HttpStatusCode.NotFound, "No category info found");
        (await PutAsync(client, $"/api/v2/groups/{expectedId}", new { group_id = 9 })).AssertError(HttpStatusCode.Conflict, "Cannot change group_id");
        (await PutAsync(client, "/api/v2/groups/999", new { @default = 1 })).AssertError(HttpStatusCode.Conflict, "Setting Guest as default group is not allowed");
        (await PutAsync(client, "/api/v2/groups/4", new { @default = 1 })).AssertSuccess("Group info updated");
        (await PutAsync(client, "/api/v2/groups/2", new { group = "Family plus" })).AssertSuccess("Group info updated");

        await _factory.AddUserAsync(Unique("member"), expectedId);
        (await DeleteAsync(client, $"/api/v2/groups/{expectedId}")).AssertError(HttpStatusCode.Conflict, "Cannot delete group as group still has users assigned to it");
        (await DeleteAsync(client, "/api/v2/groups/0")).AssertError(HttpStatusCode.Conflict, "Cannot delete group: Admin as it is not allowed");
        (await DeleteAsync(client, "/api/v2/groups/2")).AssertError(HttpStatusCode.Conflict, "Cannot delete group: Family plus as it is not allowed");
        // A built-in group with members gets Organizr's members answer, which comes before HomePort's own rule.
        await _factory.AddUserAsync(Unique("in-user-group"), GroupLevels.User);
        (await DeleteAsync(client, "/api/v2/groups/4")).AssertError(HttpStatusCode.Conflict, "Cannot delete group as group still has users assigned to it");
        (await DeleteAsync(client, "/api/v2/groups/999")).AssertError(HttpStatusCode.Conflict, "Cannot delete group: Guest as it is not allowed");
        (await DeleteAsync(client, "/api/v2/groups/555")).AssertError(HttpStatusCode.NotFound, "id not found");

        await _factory.UpdateAsync(db => db.Users.Where(u => u.GroupId == expectedId).ExecuteDeleteAsync());
        (await DeleteAsync(client, $"/api/v2/groups/{expectedId}")).AssertSuccess(null, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Nobody_locks_themself_not_even_the_only_admin()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("sole-admin", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);

        (await PutAsync(client, $"/api/v2/users/{admin.Id}", new { locked = 1 })).AssertError(HttpStatusCode.Conflict, "Cannot disable or lock your own user");

        Assert.False(await factory.QueryAsync(db => db.Users.Where(u => u.Id == admin.Id).Select(u => u.Locked).SingleAsync()));
    }

    [Fact]
    public async Task Changing_your_own_password_or_email_takes_your_current_password()
    {
        var user = await AddUserWithPasswordAsync("own-password-1");
        using var client = await _factory.SignedInClientAsync(user);
        var path = $"/api/v2/users/{user.Id}";
        var before = await _factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id));

        (await PutAsync(client, path, new { password = "attacker-password" }))
            .AssertError(HttpStatusCode.Forbidden, "Send current_password to change your own user name, password or email address.");
        (await PutAsync(client, path, new { username = Unique("someone-else") }))
            .AssertError(HttpStatusCode.Forbidden, "Send current_password to change your own user name, password or email address.");
        (await PutAsync(client, path, new { email = "attacker@example.test", current_password = "a-guess" }))
            .AssertError(HttpStatusCode.Forbidden, "Your current password isn't right. Nothing was changed.");
        var after = await _factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id));
        Assert.Equal((before.Username, before.Email, before.PasswordHash), (after.Username, after.Email, after.PasswordHash));

        (await PutAsync(client, path, new { email = "mine@example.test", current_password = "own-password-1" })).AssertSuccess("User info updated");
        Assert.Equal("mine@example.test", await _factory.QueryAsync(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.Email).SingleAsync()));
    }

    [Fact]
    public async Task Changing_your_own_password_ends_your_other_sessions_only()
    {
        var user = await AddUserWithPasswordAsync("old-password-1");
        using var current = await _factory.SignedInClientAsync(user);
        using var other = await _factory.SignedInClientAsync(user);

        (await PutAsync(current, $"/api/v2/users/{user.Id}", new { password = "a-new-password", current_password = "old-password-1" })).AssertSuccess("User info updated");

        (await PutAsync(current, $"/api/v2/users/{user.Id}", new { image = "x" })).AssertSuccess("User info updated");
        (await PutAsync(other, $"/api/v2/users/{user.Id}", new { image = "y" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Equal(1, await _factory.QueryAsync(db => db.Sessions.CountAsync(s => s.UserId == user.Id && !s.Revoked)));
    }

    [Fact]
    public async Task An_admin_setting_a_password_ends_all_of_that_users_sessions()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("adm"), GroupLevels.Admin));
        var user = await _factory.AddUserAsync(Unique("pw"), GroupLevels.User);
        using var session = await _factory.SignedInClientAsync(user);

        (await PutAsync(admin, $"/api/v2/users/{user.Id}", new { password = "a-new-password" })).AssertSuccess("User info updated");

        Assert.Equal(0, await _factory.QueryAsync(db => db.Sessions.CountAsync(s => s.UserId == user.Id && !s.Revoked)));
    }

    [Fact]
    public async Task Concurrent_creates_with_the_same_email_make_one_user()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync(Unique("co"), GroupLevels.CoAdmin));
        var email = $"{Unique("race")}@example.test";

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            PostAsync(client, "/api/v2/users", new { username = Unique($"racer{i}"), password = "a-good-password", email })));

        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.Status));
        Assert.Equal(1, await _factory.QueryAsync(db => db.Users.CountAsync(u => u.Email == email)));
    }

    [Fact]
    public async Task Two_admins_cant_lock_each_other_out()
    {
        using var factory = new HomePortFactory();
        var first = await factory.AddUserAsync("first-admin", GroupLevels.Admin);
        var second = await factory.AddUserAsync("second-admin", GroupLevels.Admin);
        using var firstClient = await factory.SignedInClientAsync(first);
        using var secondClient = await factory.SignedInClientAsync(second);

        var session = await factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == first.Id).Select(s => s.Id).SingleAsync());
        await Confirmed.ForHoursAsync(factory.Services, new Web.Auth.CurrentUser(first.Id, first.Username, first.GroupId, session), TestContext.Current.CancellationToken);
        (await PutAsync(firstClient, $"/api/v2/users/{second.Id}", new { locked = 1 })).AssertSuccess("User info updated");
        // The locked admin is signed out, and even acting for them the guard counts no other usable admin.
        (await PutAsync(secondClient, $"/api/v2/users/{first.Id}", new { locked = 1 })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        var refused = await factory.QueryAsync(async db => await Web.Users.UserRules.CheckDisableAsync(
            db, new Web.Auth.CurrentUser(second.Id, second.Username, GroupLevels.Admin, null), (await db.Users.FindAsync(first.Id))!, TestContext.Current.CancellationToken));

        Assert.Equal("Cannot disable or lock the last admin", refused?.Message);
        Assert.False(await factory.QueryAsync(db => db.Users.Where(u => u.Id == first.Id).Select(u => u.Locked).SingleAsync()));
    }

    private Task<int> GroupOfAsync(int userId) => _factory.QueryAsync(db => db.Users.Where(u => u.Id == userId).Select(u => u.GroupId).SingleAsync());

    private async Task<User> AddUserWithPasswordAsync(string password)
    {
        var user = await _factory.AddUserAsync(Unique("own"), GroupLevels.User);
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, new PasswordHasher<User>().HashPassword(user, password))));
        return user;
    }
}
