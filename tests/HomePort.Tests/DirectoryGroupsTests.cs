using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>
/// Directory groups to HomePort groups: matching and order, nested groups, the "everyone else" rules, the guard rails
/// (local accounts, the last Admin, a directory that can't be read) and the Admin-only "Test as user".
/// </summary>
public sealed class DirectoryGroupsTests(SigninFixture fixture) : IClassFixture<SigninFixture>
{
    private const string Password = "Dir-pass-1";
    private const string LookupAccount = "svc-lookup@corp.test";
    private const string LookupPassword = "Lookup-pass-1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void The_most_privileged_match_wins_and_a_tie_goes_to_the_earlier_mapping()
    {
        var settings = Mapping(new()
        {
            ["Staff"] = GroupLevels.PowerUser,
            ["CN=HP Admins,OU=Groups,DC=corp,DC=test"] = GroupLevels.Admin,
            [@"CORP\hp-coadmins"] = GroupLevels.CoAdmin,
            ["Family"] = GroupLevels.PowerUser,
        });
        var staff = Group("Staff");
        var family = Group("Family");
        // DNs compare without case and spaces around separators; names by cn or sAMAccountName after a DOMAIN\ prefix.
        var admins = new LdapGroup("cn=hp admins, ou=groups,dc=corp, dc=test", []);
        var coAdmins = new LdapGroup("CN=HomePort Co-Admins,OU=Groups,DC=corp,DC=test", ["HomePort Co-Admins", "hp-coadmins"]);

        var all = DirectoryGroupMapper.Decide(settings, new LdapGroups([family, staff, coAdmins, admins]));
        Assert.Equal(DirectoryGroupOutcome.Mapped, all.Outcome);
        Assert.Equal(GroupLevels.Admin, all.GroupId);
        Assert.Equal(["Staff", "CN=HP Admins,OU=Groups,DC=corp,DC=test", @"CORP\hp-coadmins", "Family"], all.Matches.Select(m => m.Key));

        Assert.Equal(GroupLevels.CoAdmin, DirectoryGroupMapper.Decide(settings, new LdapGroups([staff, coAdmins])).GroupId);

        var tie = DirectoryGroupMapper.Decide(settings, new LdapGroups([family, staff]));
        Assert.Equal(GroupLevels.PowerUser, tie.GroupId);
        Assert.Equal("Staff", tie.Winner!.Key);

        // An incomplete list never decides: it could demote someone.
        Assert.Equal(DirectoryGroupOutcome.Unreadable, DirectoryGroupMapper.Decide(settings, new LdapGroups([admins], Truncated: true)).Outcome);
        Assert.Equal(DirectoryGroupOutcome.Unreadable, DirectoryGroupMapper.Decide(settings, null).Outcome);
        Assert.Equal(DirectoryGroupOutcome.Keep, DirectoryGroupMapper.Decide(settings, new LdapGroups([Group("Other")])).Outcome);
    }

    [Fact]
    public void Nested_groups_use_the_in_chain_rule_and_only_on_active_directory()
    {
        var settings = Mapping(new() { ["HP Admins"] = GroupLevels.Admin }, s => s.NestedGroups = true);

        Assert.True(settings.Query(new LdapSettings { DirectoryType = "activeDirectory" })!.Nested);
        Assert.False(settings.Query(new LdapSettings { DirectoryType = "openLdap" })!.Nested);
        Assert.Equal(
            @"(&(objectClass=group)(member:1.2.840.113556.1.4.1941:=CN=Nia \28test\29,OU=People,DC=corp,DC=test))",
            LdapFilter.ForGroupsOf("CN=Nia (test),OU=People,DC=corp,DC=test", "activeDirectory", nested: true));
        Assert.Equal("(&(objectClass=group)(member=CN=Nia,DC=corp,DC=test))", LdapFilter.ForGroupsOf("CN=Nia,DC=corp,DC=test", "activeDirectory", nested: false));
        Assert.Equal("(|(member=uid=nia,dc=test)(uniqueMember=uid=nia,dc=test))", LdapFilter.ForGroupsOf("uid=nia,dc=test", "openLdap", nested: true));
    }

    [Fact]
    public async Task Sign_ins_follow_the_directory_and_audit_each_change_like_any_group_change()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin });
        AddPerson("gia", "HP Power");

        Assert.Equal(HttpStatusCode.OK, await SignInAsync("gia"));
        var gia = await UserAsync("gia");
        Assert.Equal(GroupLevels.PowerUser, gia.GroupId);
        Assert.EndsWith("; in group 3", Assert.Single(await AuditAsync("user.create"), a => a.UserId == gia.Id).Detail, StringComparison.Ordinal);

        AddPerson("gia", "HP Power", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("gia"));
        Assert.Equal(GroupLevels.Admin, (await UserAsync("gia")).GroupId);
        var change = Assert.Single(await AuditAsync("user.update"), a => a.Detail!.StartsWith($"User {gia.Id} 'gia'", StringComparison.Ordinal));
        Assert.Equal($"User {gia.Id} 'gia': group 3 to 0, {DirectoryGroupSync.PasswordCleared}, from {DirectoryGroupSync.AuditSource}", change.Detail);
        Assert.Null(change.UserId);
    }

    [Fact]
    public async Task Nested_groups_only_count_when_switched_on()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Super"] = GroupLevels.SuperUser });
        AddPerson("nia", "Staff");
        fixture.Ldap.NestedGroups["nia"] = [Group("HP Super")];

        Assert.Equal(HttpStatusCode.OK, await SignInAsync("nia"));
        Assert.Equal(GroupLevels.User, (await UserAsync("nia")).GroupId);
        Assert.False(LastLookup("nia@corp.test").Groups!.Nested);

        await UseLdapAsync(g => (g.Mappings, g.NestedGroups) = (new() { ["HP Super"] = GroupLevels.SuperUser }, true));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("nia"));
        Assert.Equal(GroupLevels.SuperUser, (await UserAsync("nia")).GroupId);
        Assert.True(LastLookup("nia@corp.test").Groups!.Nested);
    }

    [Fact]
    public async Task No_match_gives_the_default_group_or_refuses_sign_in()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        AddPerson("dee", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("dee"));

        AddPerson("dee");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("dee"));
        Assert.Equal(GroupLevels.PowerUser, (await UserAsync("dee")).GroupId);

        await UseLdapAsync(g => (g.Mappings, g.DefaultGroupId) = (new() { ["HP Power"] = GroupLevels.PowerUser }, GroupLevels.SuperUser));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("dee"));
        Assert.Equal(GroupLevels.SuperUser, (await UserAsync("dee")).GroupId);

        // Refused even though "both" would otherwise fall back to the local copy of the directory password.
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Power"] = GroupLevels.PowerUser }, true));
        var dee = await UserAsync("dee");
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("dee"));
        Assert.Contains(await AuditAsync("signin.directory-denied"), a => a.UserId == dee.Id);
        Assert.Equal(GroupLevels.SuperUser, (await UserAsync("dee")).GroupId);

        AddPerson("dan");
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("dan"));
        Assert.False(await fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AnyAsync(u => u.Username == "dan", Cancel)));
    }

    [Fact]
    public async Task A_refused_account_cant_get_in_with_an_old_password_or_an_open_session()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        AddPerson("ola", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ola"));
        var ola = await UserAsync("ola");
        Assert.NotNull(ola.PasswordHash);
        var session = await OpenSessionAsync(ola);

        // Out of every mapped group, and a new directory password: the old one is only HomePort's local copy now.
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Power"] = GroupLevels.PowerUser }, true));
        AddPerson("ola");
        fixture.Ldap.Accounts["ola@corp.test"] = "New-dir-pass-1";
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("ola"));

        // The new password reaches the mapping, which refuses her: the local copy and her sessions go.
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("ola", "New-dir-pass-1"));
        var refused = await UserAsync("ola");
        Assert.Null(refused.PasswordHash);
        Assert.NotEqual(ola.SecurityStamp, refused.SecurityStamp);
        Assert.True((await SessionsAsync(ola.Id)).Single(s => s.Id == session).Revoked);
        Assert.Contains(await AuditAsync("signin.directory-denied"), a => a.UserId == ola.Id && a.Detail!.Contains("sessions ended", StringComparison.Ordinal));

        // Someone the mapping allows still gets in with the local copy while the directory can't be reached.
        AddPerson("uma", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("uma"));
        fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        try
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync("uma"));
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("ola", Password));
        }
        finally
        {
            fixture.Ldap.Outage = null;
        }
    }

    [Fact]
    public async Task A_promotion_to_Co_Admin_or_Admin_drops_the_local_password_copy_and_earlier_sessions()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin, ["HP Deputies"] = GroupLevels.CoAdmin });
        await UseLookupAccountAsync();
        AddPerson("pam", "HP Power");
        AddPerson("rex", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("pam"));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("rex"));
        var pam = await UserAsync("pam");
        var rex = await UserAsync("rex");
        Assert.NotNull(pam.PasswordHash);
        var pamSession = await OpenSessionAsync(pam);
        var rexSession = await OpenSessionAsync(rex);

        // At sign-in: promoted, no local copy kept, earlier sessions ended, and this sign-in's session works.
        AddPerson("pam", "HP Power", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("pam"));
        var promoted = await UserAsync("pam");
        Assert.Equal(GroupLevels.Admin, promoted.GroupId);
        Assert.Null(promoted.PasswordHash);
        var sessions = await SessionsAsync(pam.Id);
        Assert.True(sessions.Single(s => s.Id == pamSession).Revoked);
        Assert.Single(sessions, s => !s.Revoked);
        Assert.Contains(await AuditAsync("user.update"), a => a.Detail == $"User {pam.Id} 'pam': group 3 to 0, {DirectoryGroupSync.PasswordCleared}, from {DirectoryGroupSync.AuditSource}");

        // The old password no longer works as an Admin, even while the directory can't be reached.
        fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("pam"));
        }
        finally
        {
            fixture.Ldap.Outage = null;
        }

        // In the scheduled refresh: the same for a Co-Admin.
        AddPerson("rex", "HP Deputies");
        await Refresh().RefreshAsync(Cancel);
        var deputy = await UserAsync("rex");
        Assert.Equal(GroupLevels.CoAdmin, deputy.GroupId);
        Assert.Null(deputy.PasswordHash);
        Assert.NotEqual(rex.SecurityStamp, deputy.SecurityStamp);
        Assert.True((await SessionsAsync(rex.Id)).Single(s => s.Id == rexSession).Revoked);
    }

    [Fact]
    public async Task A_user_name_longer_than_a_directory_link_holds_still_follows_the_mapping()
    {
        // The link keeps the first 200 characters of the name; the account keeps all of them.
        var name = "long." + new string('n', 225);
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Super"] = GroupLevels.SuperUser });
        AddPerson(name, "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));
        Assert.Equal(GroupLevels.PowerUser, (await UserAsync(name)).GroupId);

        AddPerson(name, "HP Super");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));
        Assert.Equal(GroupLevels.SuperUser, (await UserAsync(name)).GroupId);

        // As an Admin it needs its own primary link at every sign-in, compared in the link's form too.
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin });
        AddPerson(name, "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));
        Assert.Equal(GroupLevels.Admin, (await UserAsync(name)).GroupId);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));

        AddPerson(name, "HP Power");
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Super"] = GroupLevels.SuperUser }, true));
        await fixture.AddUserAsync("long-name-keeper", null, GroupLevels.Admin);
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(name));
        Assert.Null((await UserAsync(name)).PasswordHash);
    }

    [Fact]
    public async Task A_directory_password_copy_never_survives_a_promotion_to_Co_Admin_or_Admin()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin });
        AddPerson("cora", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("cora"));
        var cora = await UserAsync("cora");
        Assert.NotNull(cora.PasswordHash);

        // An admin makes her a Co-Admin by hand: the copy the directory sign-ins saved goes, and so do her open sessions.
        var session = await OpenSessionAsync(cora);
        var admin = await fixture.AddUserAsync("promoting-admin", null, GroupLevels.Admin);
        var form = HomePort.Web.Users.UserForm.From(cora);
        form.GroupId = GroupLevels.CoAdmin;
        Assert.Null(await fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
            return await HomePort.Web.Admin.AdminWrite.RunAsync(db, () => HomePort.Web.Users.UserFormSave.UpdateAsync(
                db, s.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), caller, cora.Id, form, TimeProvider.System, Cancel), Cancel);
        }));
        var coAdmin = await UserAsync("cora");
        Assert.Equal(GroupLevels.CoAdmin, coAdmin.GroupId);
        Assert.Null(coAdmin.PasswordHash);
        Assert.NotEqual(cora.SecurityStamp, coAdmin.SecurityStamp);
        Assert.Contains(await AuditAsync("user.update"), a => a.Detail == $"User {cora.Id} 'cora': group 3 to 1, {DirectoryGroupSync.PasswordCleared}");
        Assert.True((await SessionsAsync(cora.Id)).Single(s => s.Id == session).Revoked);

        // A Co-Admin still holding a copy from before (an earlier version kept it): the mapping's promotion to Admin removes it.
        await fixture.Factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == cora.Id, Cancel);
            row.PasswordHash = LocalPasswords.Hash(row, Password);
            await db.SaveChangesAsync(Cancel);
        });
        AddPerson("cora", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("cora"));
        var promoted = await UserAsync("cora");
        Assert.Equal(GroupLevels.Admin, promoted.GroupId);
        Assert.Null(promoted.PasswordHash);
        Assert.Contains(await AuditAsync("user.update"), a =>
            a.Detail == $"User {cora.Id} 'cora': group 1 to 0, {DirectoryGroupSync.PasswordCleared}, from {DirectoryGroupSync.AuditSource}");
        fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("cora"));
        }
        finally
        {
            fixture.Ldap.Outage = null;
        }
    }

    [Fact]
    public async Task A_promotion_through_the_users_API_drops_the_copy_and_ends_the_sessions_too()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        AddPerson("abe", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("abe"));
        var abe = await UserAsync("abe");
        var session = await OpenSessionAsync(abe);
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("api-promoting-admin", Password, GroupLevels.Admin));

        // A session promotes through the API only while sensitive actions don't ask for a second factor (issue #257).
        (await PutAsync(admin, $"/api/v2/users/{abe.Id}", new { group_id = GroupLevels.Admin })).AssertError(HttpStatusCode.Forbidden, HomePort.Web.Users.UserFormSave.PromoteOnUsersPage);
        await WithoutSecondFactorAsync(async () =>
            (await PutAsync(admin, $"/api/v2/users/{abe.Id}", new { group_id = GroupLevels.Admin, current_password = Password })).AssertSuccess("User info updated"));

        var promoted = await UserAsync("abe");
        Assert.Equal(GroupLevels.Admin, promoted.GroupId);
        Assert.Null(promoted.PasswordHash);
        Assert.NotEqual(abe.SecurityStamp, promoted.SecurityStamp);
        Assert.True((await SessionsAsync(abe.Id)).Single(s => s.Id == session).Revoked);
    }

    [Fact]
    public async Task A_linked_account_that_isnt_a_directory_account_cant_be_made_an_admin()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        AddPerson("ida", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ida"));
        var ida = await UserAsync("ida");
        // An imported account that picked up its link by signing in through the directory keeps its own origin.
        await fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == ida.Id, Cancel)).AuthSource = "import";
            await db.SaveChangesAsync(Cancel);
        });
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("linked-promoting-admin", null, GroupLevels.Admin));

        (await PutAsync(admin, $"/api/v2/users/{ida.Id}", new { group_id = GroupLevels.Admin })).AssertError(HttpStatusCode.Conflict,
            "ida has a directory link but isn't a directory account. Choose Make local first, then Link to directory if they should sign in with the directory.");

        var kept = await UserAsync("ida");
        Assert.NotEqual(GroupLevels.Admin, kept.GroupId);
        Assert.NotNull(kept.PasswordHash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unlinked_account_holding_a_directory_password_copy_cant_be_made_an_admin_until_it_has_its_own(bool madeLocal)
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        var name = madeLocal ? "ulla" : "ursa";
        AddPerson(name, "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));
        // As "admin unlink <name> ldap" (or make-local) leaves an imported account: no link, the cached directory password.
        await fixture.Factory.UpdateAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Username == name, Cancel);
            user.AuthSource = madeLocal ? "local" : "import";
            await db.ExternalLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync(Cancel);
            db.ExternalLogins.Add(new ExternalLogin { Provider = "organizr-import", Issuer = "organizr", Subject = name, UserId = user.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        var uma = await UserAsync(name);
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync(name + "-promoting-admin", Password, GroupLevels.Admin));

        await WithoutSecondFactorAsync(async () =>
        {
            (await PutAsync(admin, $"/api/v2/users/{uma.Id}", new { group_id = GroupLevels.CoAdmin })).AssertError(HttpStatusCode.Conflict,
                $"{name}'s saved password is a copy of their directory password. Set a new password for them first, or Link to directory.");

            (await PutAsync(admin, $"/api/v2/users/{uma.Id}", new { password = "Chosen-pass-9" })).AssertSuccess("User info updated");
            (await PutAsync(admin, $"/api/v2/users/{uma.Id}", new { group_id = GroupLevels.CoAdmin, current_password = Password })).AssertSuccess("User info updated");
        });
        var promoted = await UserAsync(name);
        Assert.Equal(GroupLevels.CoAdmin, promoted.GroupId);
        Assert.NotNull(promoted.PasswordHash);
    }

    [Fact]
    public async Task The_refresh_looks_a_long_name_up_by_the_whole_name_not_the_link_s_cut()
    {
        var name = "pre." + new string('p', 226);
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Super"] = GroupLevels.SuperUser, ["HP Admins"] = GroupLevels.Admin });
        await UseLookupAccountAsync();
        AddPerson(name, "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));

        // Someone else's entry is exactly the first 200 characters of the name, the part the link keeps.
        AddPerson(name[..200], "HP Admins");
        AddPerson(name, "HP Super");
        await Refresh().RefreshAsync(Cancel);

        Assert.Equal(GroupLevels.SuperUser, (await UserAsync(name)).GroupId);
        Assert.Contains(fixture.Ldap.Binds, b => b.Name == LookupAccount && b.Lookup?.LoginName == name);
        Assert.DoesNotContain(fixture.Ldap.Binds, b => b.Name == LookupAccount && b.Lookup?.LoginName == name[..200]);
    }

    [Fact]
    public async Task Local_accounts_never_change_or_get_refused()
    {
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Admins"] = GroupLevels.Admin }, true));
        var lou = await fixture.AddUserAsync("lou", Password, email: "lou@example.test");
        AddPerson("lou", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("lou"));
        Assert.Equal(GroupLevels.User, (await fixture.ReloadAsync(lou.Id)).GroupId);

        AddPerson("lou");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("lou"));
        Assert.Equal(GroupLevels.User, (await fixture.ReloadAsync(lou.Id)).GroupId);
    }

    [Fact]
    public async Task The_last_active_Admin_is_never_demoted_by_the_mapping()
    {
        // A database of its own: the count of Admins must be exactly what this test makes it.
        using var own = new SigninFixture();
        var ldap = Ldap(g => (g.Mappings, g.DefaultGroupId) = (new() { ["HP Admins"] = GroupLevels.Admin }, GroupLevels.User));
        await own.SaveAsync(LdapSettings.Section, ldap);
        Add(own.Ldap, "ada", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(own, "ada"));
        var ada = await own.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Username == "ada", Cancel));
        Assert.Equal(GroupLevels.Admin, ada.GroupId);

        // Out of the Admin group in the directory, but nobody else could administer HomePort.
        Add(own.Ldap, "ada");
        await own.AddUserAsync("locked-admin", "Some-pass-1", GroupLevels.Admin, change: u => u.Locked = true);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(own, "ada"));
        Assert.Equal(GroupLevels.Admin, (await own.ReloadAsync(ada.Id)).GroupId);
        Assert.Single(await own.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.Where(a => a.Action == "ldap.lastAdminKept" && a.UserId == ada.Id).ToListAsync(Cancel)));

        await own.AddUserAsync("other-admin", "Some-pass-1", GroupLevels.Admin);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(own, "ada"));
        Assert.Equal(GroupLevels.User, (await own.ReloadAsync(ada.Id)).GroupId);
    }

    [Fact]
    public async Task A_directory_that_cant_be_read_keeps_everyones_group()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        await UseLookupAccountAsync();
        AddPerson("una", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("una"));
        var una = await UserAsync("una");
        Assert.Equal(GroupLevels.PowerUser, una.GroupId);

        // From here on, the mapping says "the default group" for her.
        AddPerson("una");
        await UseLdapAsync(g => (g.Mappings, g.DefaultGroupId) = (new() { ["HP Power"] = GroupLevels.PowerUser }, GroupLevels.SuperUser));

        // Unreachable: "both" signs her in with the local copy of her password, and nothing about her group changes.
        fixture.Ldap.Outage = LdapBindStatus.Unreachable;
        try
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync("una"));
            var refresh = await Refresh().RefreshAsync(Cancel);
            Assert.Equal(new DirectoryAttributeRefreshResult(0, FailedBind: LdapBindStatus.Unreachable), refresh);
            // "Refresh linked accounts now" warns instead of reporting a successful refresh.
            Assert.True(refresh.Stopped);
            Assert.StartsWith("The lookup account couldn't search the directory (Unreachable)", refresh.Message, StringComparison.Ordinal);
            Assert.Equal(GroupLevels.PowerUser, (await fixture.ReloadAsync(una.Id)).GroupId);
        }
        finally
        {
            fixture.Ldap.Outage = null;
        }

        // Reachable, but her groups can't be read.
        fixture.Ldap.People["una"] = fixture.Ldap.People["una"] with { Groups = null };
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("una"));
        Assert.Equal(GroupLevels.PowerUser, (await fixture.ReloadAsync(una.Id)).GroupId);

        // Readable again: the scheduled refresh applies the mapping too.
        AddPerson("una");
        await Refresh().RefreshAsync(Cancel);
        Assert.Equal(GroupLevels.SuperUser, (await fixture.ReloadAsync(una.Id)).GroupId);
    }

    [Fact]
    public async Task Test_as_user_is_for_admins_only_and_says_which_group_and_why()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Super"] = GroupLevels.SuperUser });
        await UseLookupAccountAsync();
        AddPerson("pia", "HP Power", "HP Super", "Unmapped");
        var body = new { username = "pia" };

        using var anonymous = await fixture.Factory.AnonymousClient().PostAsJsonAsync(DirectoryGroupEndpoints.PreviewPath, body, Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (var level in new[] { GroupLevels.User, GroupLevels.CoAdmin })
        {
            using var client = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync($"preview-{level}", null, level));
            using var refused = await client.PostAsJsonAsync(DirectoryGroupEndpoints.PreviewPath, body, Cancel);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("preview-admin", null, GroupLevels.Admin));
        using (var crossSite = new HttpRequestMessage(HttpMethod.Post, DirectoryGroupEndpoints.PreviewPath) { Content = JsonContent.Create(body) })
        {
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var refused = await admin.SendAsync(crossSite, Cancel);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var response = await admin.PostAsJsonAsync(DirectoryGroupEndpoints.PreviewPath, body, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
        Assert.Equal("ok", result.GetProperty("status").GetString());
        Assert.Equal(GroupLevels.SuperUser, result.GetProperty("groupId").GetInt32());
        Assert.Contains("\"HP Super\"", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(3, result.GetProperty("groupCount").GetInt32());
        Assert.Contains("first sign-in creates one", result.GetProperty("account").GetString(), StringComparison.Ordinal);
        // Looked up with the lookup account, never with anyone's password.
        Assert.Equal(LookupAccount, fixture.Ldap.Binds[^1].Name);
        Assert.Contains(await AuditAsync("ldap.groups-preview"), a => a.Username == "preview-admin");
    }

    [Fact]
    public async Task The_page_is_for_admins_only_and_the_sign_in_page_links_to_it()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("groups-page-admin", null, GroupLevels.Admin));
        using var coAdmin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("groups-page-coadmin", null, GroupLevels.CoAdmin));
        var page = new Uri(HomePort.Web.Components.Admin.DirectoryGroupsPage.Path, UriKind.Relative);

        using var allowed = await admin.GetAsync(page, Cancel);
        using var denied = await coAdmin.GetAsync(page, Cancel);
        using var signIn = await admin.GetAsync(new Uri("/admin/signin", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Test as user", await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains($"href=\"{HomePort.Web.Components.Admin.DirectoryGroupsPage.Path}\"", await signIn.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mapping_people_to_Admin_needs_a_confirmation()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        var admin = await fixture.AddUserAsync("confirming-admin", null, GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, "not-confirmed-yet");
        var submitted = Mapping(new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin });

        Task<HomePort.Web.Admin.AdminError?> SaveAsync(bool confirmed) => fixture.WithScopeAsync(s =>
            DirectoryGroupsAdmin.SaveAsync(s, caller, TimeProvider.System, submitted, confirmed, null, Cancel));

        Assert.Same(DirectoryGroupsAdmin.ConfirmAdmin, await SaveAsync(confirmed: false));
        // The Admin also confirms it's them (issue #257).
        Assert.Equal("stepup.needs-2fa", (await SaveAsync(confirmed: true))?.Code);
        await fixture.WithScopeAsync(s => Task.FromResult(caller = Confirmed.Caller(s, admin)));
        Assert.Null(await SaveAsync(confirmed: true));
        // Saving it again unchanged asks nothing new.
        Assert.Null(await SaveAsync(confirmed: false));
        var saved = await fixture.WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, Cancel));
        Assert.Equal(GroupLevels.Admin, saved.Groups.Mappings["HP Admins"]);

        var coAdmin = new CurrentUser(admin.Id, admin.Username, GroupLevels.CoAdmin, null);
        Assert.Same(DirectoryGroupsAdmin.OnlyAdmins, await fixture.WithScopeAsync(s =>
            DirectoryGroupsAdmin.SaveAsync(s, coAdmin, TimeProvider.System, submitted, true, null, Cancel)));
    }

    // Sensitive actions don't ask for a second factor while work runs: these tests are about the directory
    // (StepUpGapsTests covers the asking). The fixture is shared, so it asks again afterwards.
    private async Task WithoutSecondFactorAsync(Func<Task> work)
    {
        await SaveStepUpAsync(new StepUpSettings { Required = false });
        try
        {
            await work();
        }
        finally
        {
            await SaveStepUpAsync(new StepUpSettings());
        }
    }

    private Task<bool> SaveStepUpAsync(StepUpSettings settings) => fixture.WithScopeAsync(async s =>
    {
        await s.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, settings, Cancel);
        return true;
    });

    [Fact]
    public void Any_change_to_who_becomes_an_Admin_or_Co_Admin_needs_a_confirmation()
    {
        var admins = Mapping(new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins"] = GroupLevels.Admin });
        var defaultAdmin = Mapping(new() { ["HP Power"] = GroupLevels.PowerUser, ["Family"] = GroupLevels.User }, s => s.DefaultGroupId = GroupLevels.Admin);

        // Nested groups bring more people into the same Admin mapping.
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(admins.Mappings, s => s.NestedGroups = true)));
        // A Co-Admin mapping, and a renamed or reordered privileged one.
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(new(admins.Mappings) { ["HP Deputies"] = GroupLevels.CoAdmin })));
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Admins 2"] = GroupLevels.Admin })));
        // With "everyone else" an Admin, removing any mapping lets more people fall through to it.
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(defaultAdmin, Mapping(new() { ["HP Power"] = GroupLevels.PowerUser }, s => s.DefaultGroupId = GroupLevels.Admin)));
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(Mapping(defaultAdmin.Mappings, s => (s.DefaultGroupId, s.DenyWhenNoMatch) = (GroupLevels.Admin, true)), defaultAdmin));
        Assert.True(DirectoryGroupsAdmin.NeedsConfirmation(Mapping(admins.Mappings, s => s.Enabled = false), admins));

        // Unchanged, only ordinary mappings changing next to an Admin mapping, or nobody privileged at all: no question.
        Assert.False(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(admins.Mappings)));
        Assert.False(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(new(admins.Mappings) { ["Family"] = GroupLevels.User })));
        Assert.False(DirectoryGroupsAdmin.NeedsConfirmation(admins, Mapping(new() { ["Family"] = GroupLevels.User }, s => s.NestedGroups = true)));
    }

    [Fact]
    public void The_confirmation_names_every_group_and_everyone_else_when_both_become_Admins()
    {
        var text = DirectoryGroupsAdmin.PrivilegedPopulations(
            Mapping(new() { ["HP Admins"] = GroupLevels.Admin, ["HP Deputies"] = GroupLevels.CoAdmin, ["Family"] = GroupLevels.User }, s => s.DefaultGroupId = GroupLevels.Admin));

        Assert.Equal(
            "everyone in \"HP Admins\" becomes an Admin, everyone in \"HP Deputies\" becomes a Co-Admin and every directory account no mapping matches becomes an Admin",
            text);
    }

    [Fact]
    public void Distinguished_names_keep_multi_valued_RDNs_apart_from_escaped_text()
    {
        Assert.NotEqual(LdapNames.NormalizeDn("CN=Admins+UID=123,DC=corp,DC=test"), LdapNames.NormalizeDn(@"CN=Admins\+UID\=123,DC=corp,DC=test"));
        Assert.NotEqual(LdapNames.NormalizeDn(@"CN=a\,b,DC=test"), LdapNames.NormalizeDn("CN=a,b,DC=test"));
        Assert.NotEqual(LdapNames.NormalizeDn(@"CN=a\;b,DC=test"), LdapNames.NormalizeDn("CN=a;b,DC=test"));
        // The same name however it's written: case, spaces, attribute order in the RDN, hex or character escapes.
        Assert.Equal(LdapNames.NormalizeDn("uid=123 + cn=Admins, dc=corp,dc=test"), LdapNames.NormalizeDn("CN=Admins+UID=123,DC=corp,DC=test"));
        Assert.Equal(LdapNames.NormalizeDn(@"CN=a\2Cb,DC=test"), LdapNames.NormalizeDn(@"CN=a\,b,DC=test"));
        Assert.Equal("Admins", LdapNames.FirstValue("UID=123+CN=Admins,DC=corp,DC=test"));

        var multi = new LdapGroup("CN=Admins+UID=123,OU=Groups,DC=corp,DC=test", []);
        Assert.True(DirectoryGroupMapper.Matches("cn=admins+uid=123,ou=groups,dc=corp,dc=test", multi));
        Assert.False(DirectoryGroupMapper.Matches(@"CN=Admins\+UID\=123,OU=Groups,DC=corp,DC=test", multi));
    }

    [Fact]
    public async Task A_group_change_needs_the_exact_directory_link_and_the_stamp_the_password_was_checked_under()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser, ["HP Super"] = GroupLevels.SuperUser });
        AddPerson("kim", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("kim"));
        var kim = await UserAsync("kim");
        var settings = Mapping(new() { ["HP Super"] = GroupLevels.SuperUser });
        var decision = DirectoryGroupMapper.Decide(settings, new LdapGroups([Group("HP Super")]));
        var issuer = PasswordSignIn.DirectoryIssuer(Ldap(_ => { }));

        Task<DirectoryGroupChange?> ApplyAsync(IdentityLink link, string? stamp) => fixture.WithScopeAsync(s => DirectoryGroupSync.ApplyAsync(
            s.GetRequiredService<HomePortDb>(), settings, kim.Id, link, stamp, decision, DateTime.UtcNow, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Cancel));

        // Another directory's link, or a password reset committed since the password was checked: nothing changes.
        Assert.Null(await ApplyAsync(new IdentityLink(DirectoryIdentity.Provider, "ldaps://other.test:636/dc=corp,dc=test", "kim"), null));
        Assert.Null(await ApplyAsync(new IdentityLink(DirectoryIdentity.Provider, issuer, "kim"), "a-stamp-from-before-a-reset"));
        Assert.Equal(GroupLevels.PowerUser, (await UserAsync("kim")).GroupId);
        Assert.NotNull(await ApplyAsync(new IdentityLink(DirectoryIdentity.Provider, issuer, "kim"), kim.SecurityStamp));
        Assert.Equal(GroupLevels.SuperUser, (await UserAsync("kim")).GroupId);

        // The refresh: an admin removes the link while the lookup is under way, so its result no longer applies.
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        await UseLookupAccountAsync();
        AddPerson("kim", "HP Power");
        fixture.Ldap.DuringBind = () => fixture.Factory.UpdateAsync(db =>
            db.ExternalLogins.Where(l => l.UserId == kim.Id && l.Provider == DirectoryIdentity.Provider).ExecuteDeleteAsync(Cancel));
        try
        {
            await Refresh().RefreshAsync(Cancel);
        }
        finally
        {
            fixture.Ldap.DuringBind = null;
        }

        Assert.Equal(GroupLevels.SuperUser, (await UserAsync("kim")).GroupId);
    }

    [Fact]
    public async Task A_refusal_only_clears_the_account_its_directory_link_reaches()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        AddPerson("vic", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("vic"));
        var vic = await UserAsync("vic");
        var session = await OpenSessionAsync(vic);

        // Her directory link was removed (an admin unlinked her), and the mapping now refuses her.
        await fixture.Factory.UpdateAsync(db => db.ExternalLogins.Where(l => l.UserId == vic.Id && l.Provider == DirectoryIdentity.Provider).ExecuteDeleteAsync(Cancel));
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Power"] = GroupLevels.PowerUser }, true));
        AddPerson("vic");

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("vic"));
        var after = await UserAsync("vic");
        Assert.Equal(vic.PasswordHash, after.PasswordHash);
        Assert.Equal(vic.SecurityStamp, after.SecurityStamp);
        Assert.False((await SessionsAsync(vic.Id)).Single(s => s.Id == session).Revoked);

        // A password reset committed while the directory was answering: refused too, and the reset stays as it was.
        AddPerson("wes", "HP Power");
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("wes"));
        var wes = await UserAsync("wes");
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Power"] = GroupLevels.PowerUser }, true));
        AddPerson("wes");
        const string ResetStamp = "stamp-set-by-a-password-reset";
        fixture.Ldap.DuringBind = () => fixture.Factory.UpdateAsync(db =>
            db.Users.Where(u => u.Id == wes.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, ResetStamp), Cancel));
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("wes"));
        }
        finally
        {
            fixture.Ldap.DuringBind = null;
        }

        var reset = await UserAsync("wes");
        Assert.Equal(ResetStamp, reset.SecurityStamp);
        Assert.Equal(wes.PasswordHash, reset.PasswordHash);
    }

    [Fact]
    public async Task Test_as_user_counts_the_most_privileged_mapping_and_the_exemptions()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Power"] = GroupLevels.PowerUser });
        await UseLookupAccountAsync();
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("exempt-preview-admin", null, GroupLevels.Admin));

        // One group matching two mappings: the later, more privileged one counts, as at sign-in.
        AddPerson("max", "HP Staff");
        var twice = await PreviewAsync(admin, "max", Mapping(new() { ["HP Staff"] = GroupLevels.PowerUser, ["CN=HP Staff,OU=Groups,DC=corp,DC=test"] = GroupLevels.SuperUser }));
        var row = twice.GetProperty("groups")[0];
        Assert.Equal(GroupLevels.SuperUser, row.GetProperty("mappedTo").GetInt32());
        Assert.Equal("CN=HP Staff,OU=Groups,DC=corp,DC=test", row.GetProperty("mappedBy").GetString());

        // A local account with that name is never refused or moved.
        await fixture.AddUserAsync("leo", Password);
        AddPerson("leo");
        var local = await PreviewAsync(admin, "leo", Mapping(new() { ["HP Admins"] = GroupLevels.Admin }, s => s.DenyWhenNoMatch = true));
        Assert.False(local.GetProperty("denied").GetBoolean());
        Assert.Equal(JsonValueKind.Null, local.GetProperty("groupId").ValueKind);
        Assert.DoesNotContain("refused", local.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("local HomePort account", local.GetProperty("account").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_as_user_says_the_last_active_Admin_is_never_refused_or_demoted()
    {
        using var own = new SigninFixture();
        await own.SaveAsync(LdapSettings.Section, Ldap(g => g.Mappings = new() { ["HP Admins"] = GroupLevels.Admin }));
        own.Ldap.Accounts[LookupAccount] = LookupPassword;
        await own.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, LookupPassword, Cancel);
            return true;
        });
        Add(own.Ldap, "ada", "HP Admins");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(own, "ada"));
        var ada = await own.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Username == "ada", Cancel));
        using var client = await own.Factory.SignedInClientAsync(ada);
        Add(own.Ldap, "ada");

        var refused = await PreviewAsync(client, "ada", Mapping(new() { ["HP Admins"] = GroupLevels.Admin }, s => s.DenyWhenNoMatch = true));
        Assert.False(refused.GetProperty("denied").GetBoolean());
        Assert.Equal(GroupLevels.Admin, refused.GetProperty("groupId").GetInt32());
        Assert.Contains("last active Admin", refused.GetProperty("message").GetString(), StringComparison.Ordinal);

        var demoted = await PreviewAsync(client, "ada", Mapping(new() { ["HP Admins"] = GroupLevels.Admin }, s => s.DefaultGroupId = GroupLevels.User));
        Assert.Equal(GroupLevels.Admin, demoted.GetProperty("groupId").GetInt32());
        Assert.StartsWith("Admin: they're the last active Admin, so they stay Admin.", demoted.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_as_user_follows_an_address_to_its_account_like_sign_in_and_never_to_a_look_alike()
    {
        var mapping = Mapping(new() { ["HP Power"] = GroupLevels.PowerUser });
        await UseLdapAsync(g => g.Mappings = mapping.Mappings);
        await UseLookupAccountAsync();
        AddPerson("vera", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("vera"));
        Assert.Equal("vera@corp.test", (await UserAsync("vera")).Email);
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("alias-admin", null, GroupLevels.Admin));

        // Her address finds her account, and the directory is asked about her own user name, as at sign-in.
        var byAddress = await PreviewAsync(admin, "VERA@corp.test", mapping);
        Assert.Equal("vera", LastLookup(LookupAccount).LoginName);
        Assert.StartsWith("Their directory account is in Power User", byAddress.GetProperty("account").GetString(), StringComparison.Ordinal);

        // The same short name in another domain is nobody's alias: it's looked up as typed and never reaches Vera.
        var lookAlike = await PostPreviewAsync(admin, "vera@other.test", mapping);
        Assert.Equal("not-found", lookAlike.GetProperty("status").GetString());
        Assert.Equal("vera@other.test", LastLookup(LookupAccount).LoginName);
    }

    [Fact]
    public async Task Test_as_user_says_a_first_sign_in_is_refused_when_groups_cant_be_read_and_sign_in_needs_a_match()
    {
        await UseLdapAsync(g => (g.Mappings, g.DenyWhenNoMatch) = (new() { ["HP Power"] = GroupLevels.PowerUser }, true));
        await UseLookupAccountAsync();
        AddPerson("nell");
        fixture.Ldap.People["nell"] = fixture.Ldap.People["nell"] with { Groups = null };
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("unreadable-admin", null, GroupLevels.Admin));

        var refused = await PostPreviewAsync(admin, "nell", Mapping(new() { ["HP Power"] = GroupLevels.PowerUser }, s => s.DenyWhenNoMatch = true));
        var allowed = await PostPreviewAsync(admin, "nell", Mapping(new() { ["HP Power"] = GroupLevels.PowerUser }));

        Assert.Equal(("unreadable", true), (refused.GetProperty("status").GetString(), refused.GetProperty("denied").GetBoolean()));
        Assert.Contains("first sign-in would be refused", refused.GetProperty("account").GetString(), StringComparison.Ordinal);
        Assert.False(allowed.GetProperty("denied").GetBoolean());
        // And that's what sign-in does.
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("nell"));
        Assert.False(await fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AnyAsync(u => u.Username == "nell", Cancel)));
    }

    [Fact]
    public async Task With_the_mapping_off_test_as_user_shows_what_sign_in_really_does()
    {
        await UseLdapAsync(g => g.Mappings = new() { ["HP Admins"] = GroupLevels.Admin });
        await UseLookupAccountAsync();
        AddPerson("otto", "HP Admins");
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("mapping-off-admin", null, GroupLevels.Admin));

        var off = await PreviewAsync(admin, "otto", Mapping(new() { ["HP Admins"] = GroupLevels.Admin }, s => (s.Enabled, s.DenyWhenNoMatch) = (false, true)));
        var noMatch = await PreviewAsync(admin, "otto", Mapping(new() { ["HP Power"] = GroupLevels.PowerUser }, s => (s.Enabled, s.DenyWhenNoMatch) = (false, true)));

        // What it would do switched on is still said, but only as that.
        Assert.StartsWith("The mapping is off, so sign-in changes nothing. Switched on: Admin", off.GetProperty("message").GetString(), StringComparison.Ordinal);
        foreach (var result in new[] { off, noMatch })
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("groupId").ValueKind);
            Assert.False(result.GetProperty("denied").GetBoolean());
            Assert.Equal("No HomePort account yet: their first sign-in creates one in User.", result.GetProperty("account").GetString());
        }
    }

    [Fact]
    public async Task Test_as_user_says_when_the_directory_name_is_linked_to_a_renamed_account()
    {
        var mapping = Mapping(new() { ["HP Power"] = GroupLevels.PowerUser });
        await UseLdapAsync(g => g.Mappings = mapping.Mappings);
        await UseLookupAccountAsync();
        AddPerson("ren", "HP Power");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ren"));
        await fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Username == "ren", Cancel)).Username = "ren-renamed";
            await db.SaveChangesAsync(Cancel);
        });
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("renamed-admin", null, GroupLevels.Admin));

        var result = await PostPreviewAsync(admin, "ren", mapping);

        Assert.Equal("linked-elsewhere", result.GetProperty("status").GetString());
        Assert.Contains("ren-renamed", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("ren"));
    }

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string username, DirectoryGroupSettings groups)
    {
        var result = await PostPreviewAsync(client, username, groups);
        Assert.Equal("ok", result.GetProperty("status").GetString());
        return result;
    }

    private static async Task<JsonElement> PostPreviewAsync(HttpClient client, string username, DirectoryGroupSettings groups)
    {
        using var response = await client.PostAsJsonAsync(DirectoryGroupEndpoints.PreviewPath, new { username, groups }, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
    }

    private static DirectoryGroupSettings Mapping(Dictionary<string, int> mappings, Action<DirectoryGroupSettings>? change = null)
    {
        var settings = new DirectoryGroupSettings { Enabled = true, Mappings = mappings };
        change?.Invoke(settings);
        return settings;
    }

    private static LdapSettings Ldap(Action<DirectoryGroupSettings> groups)
    {
        var ldap = new LdapSettings
        {
            Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test", BindUsername = LookupAccount,
        };
        ldap.Groups.Enabled = true;
        groups(ldap.Groups);
        return ldap;
    }

    private Task UseLdapAsync(Action<DirectoryGroupSettings> groups) => fixture.SaveAsync(LdapSettings.Section, Ldap(groups));

    private async Task UseLookupAccountAsync()
    {
        fixture.Ldap.Accounts[LookupAccount] = LookupPassword;
        await fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, LookupPassword, Cancel);
            return true;
        });
    }

    private static LdapGroup Group(string name) => new($"CN={name},OU=Groups,DC=corp,DC=test", [name]);

    private void AddPerson(string sam, params string[] groups) => Add(fixture.Ldap, sam, groups);

    private static void Add(FakeLdapGateway ldap, string sam, params string[] groups)
    {
        ldap.Accounts[sam + "@corp.test"] = Password;
        ldap.People[sam] = new LdapPerson($"{sam}@corp.test", sam, null, Groups: new LdapGroups([.. groups.Select(Group)]));
    }

    private LdapLookup LastLookup(string bindName) => fixture.Ldap.Binds.Last(b => b.Name == bindName).Lookup!;

    private DirectoryAttributeRefresh Refresh() => fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>();

    private Task<HttpStatusCode> SignInAsync(string name, string password = Password) => SignInAsync(fixture, name, password);

    private static async Task<HttpStatusCode> SignInAsync(SigninFixture target, string name, string password = Password)
    {
        using var response = await SigninFixture.CompatLoginAsync(target.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", password));
        return response.StatusCode;
    }

    // An open session of the account (as a browser would have), to see which sign-ins end it.
    private async Task<string> OpenSessionAsync(User user)
    {
        using var client = await fixture.Factory.SignedInClientAsync(user);
        return await fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(x => x.UserId == user.Id && !x.Revoked).OrderByDescending(x => x.Created).Select(x => x.Id).FirstAsync(Cancel));
    }

    private Task<List<Session>> SessionsAsync(int userId) =>
        fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.AsNoTracking().Where(x => x.UserId == userId).ToListAsync(Cancel));

    private Task<User> UserAsync(string username) =>
        fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == username, Cancel));

    private Task<List<AuditEntry>> AuditAsync(string action) =>
        fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking().Where(a => a.Action == action).ToListAsync(Cancel));
}
