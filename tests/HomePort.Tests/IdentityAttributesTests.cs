using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>Display names, principal names and other addresses from the directory: sync, sign-in names and read-only fields.</summary>
public sealed class IdentityAttributesTests(SigninFixture fixture) : IClassFixture<SigninFixture>
{
    private const string Password = "Dir-pass-1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_directory_sign_in_fills_the_mapped_attributes_and_audits_them()
    {
        await UseLdapAsync();
        AddPerson("ada", "Ada Lovelace", "ada@corp.example", "Ada@Corp.Example", "ADA.L@home.example", "ada.l@home.example", "x500:/o=corp", "guest@guest.com");

        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ada"));

        var ada = await UserAsync("ada");
        Assert.Equal("Ada Lovelace", ada.DisplayName);
        Assert.Equal("ada@corp.example", ada.PrincipalName);
        Assert.Equal("Ada@Corp.Example", ada.Email);
        Assert.Equal("ada.l@home.example", ada.OtherEmails);
        Assert.Contains(await AuditAsync("user.attributes"), a => a.UserId == ada.Id && a.Detail!.Contains("from Active Directory", StringComparison.Ordinal));
    }

    [Fact]
    public async Task People_sign_in_with_their_principal_name_or_primary_address_and_the_directory_checks_their_user_name()
    {
        await UseLdapAsync();
        AddPerson("bea", "Bea", "bea.upn@corp.example", "bea@corp.example", "bea.home@home.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("bea"));

        foreach (var name in new[] { "BEA.UPN@corp.example", "bea@corp.example" })
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync(name));
        }

        // An other address is only for delivery.
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("bea.home@home.example"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("bea@corp.example", "Wrong-pass-1"));
        Assert.All(fixture.Ldap.Binds.Where(b => b.Name.StartsWith("bea", StringComparison.Ordinal) && !b.Name.StartsWith("bea.home", StringComparison.Ordinal)), b => Assert.Equal("bea@corp.test", b.Name));
        Assert.Single(await fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username.StartsWith("bea")).ToListAsync(Cancel)));
    }

    [Fact]
    public async Task Local_accounts_sign_in_with_their_principal_name_but_not_an_other_address()
    {
        await UseLocalAsync();
        await fixture.AddUserAsync("cleo", "Cleo-pass-1", change: u => (u.PrincipalName, u.OtherEmails) = ("cleo@long.example", "cleo.alt@example.test"));

        Assert.Equal(HttpStatusCode.OK, await SignInAsync("Cleo@Long.Example", "Cleo-pass-1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("cleo.alt@example.test", "Cleo-pass-1"));
    }

    [Fact]
    public async Task An_other_address_never_makes_someone_elses_sign_in_name_ambiguous()
    {
        await UseLocalAsync();
        var owner = await fixture.AddUserAsync("owner-mo", "Mo-pass-1", email: "mo@example.test", change: u => u.PrincipalName = "mo@corp.example");
        await fixture.AddUserAsync("lister-ned", "Ned-pass-1", change: u => u.OtherEmails = "mo@example.test\nmo@corp.example\nowner-mo");

        foreach (var name in new[] { "owner-mo", "mo@example.test", "mo@corp.example" })
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync(name, "Mo-pass-1"));
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(name, "Ned-pass-1"));
        }

        Assert.Null(await fixture.WithScopeAsync(s => AccountLookup.TakenByAsync(s.GetRequiredService<HomePortDb>(), "mo@example.test", owner.Id, Cancel)));
    }

    [Fact]
    public async Task A_name_two_accounts_share_signs_in_to_neither_with_the_same_answer_as_an_unknown_name()
    {
        await UseLocalAsync();
        var first = await fixture.AddUserAsync("dup-one", "Dup-pass-1", email: "shared@example.test");
        await fixture.AddUserAsync("dup-two", "Dup-pass-2", email: "shared@example.test");
        using var client = fixture.Factory.AnonymousClient();

        using var shared = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "shared@example.test"), ("password", "Dup-pass-1"));
        using var unknown = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "nobody@example.test"), ("password", "Dup-pass-1"));

        Assert.Equal(HttpStatusCode.Unauthorized, shared.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(Cancel), await shared.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("dup-one", "Dup-pass-1"));
        Assert.DoesNotContain(await AuditAsync("signin.failed"), a => a.UserId == first.Id);
    }

    [Fact]
    public async Task Failures_under_any_name_of_an_account_share_one_lockout_counter()
    {
        await UseLocalAsync();
        var user = await fixture.AddUserAsync("eli", "Eli-pass-1", email: "eli@example.test", change: u => u.PrincipalName = "eli@corp.example");
        var throttle = fixture.Factory.Services.GetRequiredService<SignInThrottle>();

        foreach (var name in new[] { "eli", "eli@example.test", "eli@corp.example" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(name, "Wrong-pass-1"));
        }

        Assert.Equal(3, throttle.FailureCount(SignInThrottle.AccountKey(user.Id)));
        Assert.Equal(0, throttle.FailureCount(SignInThrottle.AccountKey("eli@corp.example")));
    }

    [Fact]
    public async Task A_principal_name_or_address_another_account_has_is_never_taken_and_the_old_value_stays()
    {
        await UseLdapAsync();
        var holder = await fixture.AddUserAsync("holder", null, email: "taken@corp.example", change: u => u.PrincipalName = "held@corp.example");
        AddPerson("fay", "Fay", "fay@corp.example", "fay.mail@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("fay"));

        // The directory now says Fay has the holder's principal name and address.
        AddPerson("fay", "Fay", "held@corp.example", "taken@corp.example", "fay.other@corp.example", "TAKEN@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("fay"));

        var fay = await UserAsync("fay");
        // The other addresses are only delivery addresses, so another account's address is taken as the directory gives it.
        Assert.Equal(("fay@corp.example", "fay.mail@corp.example", "fay.other@corp.example\ntaken@corp.example"), (fay.PrincipalName, fay.Email, fay.OtherEmails));
        var unchanged = await fixture.ReloadAsync(holder.Id);
        Assert.Equal(("held@corp.example", "taken@corp.example"), (unchanged.PrincipalName, unchanged.Email));
        var collisions = (await AuditAsync("user.attributes-collision")).Where(a => a.UserId == fay.Id).ToList();
        Assert.Equal(2, collisions.Count);
        Assert.All(collisions, a => Assert.Contains($"account {holder.Id}", a.Detail, StringComparison.Ordinal));
        Assert.All(collisions, a => Assert.EndsWith("; kept the old value", a.Detail, StringComparison.Ordinal));
        Assert.Contains(fixture.Factory.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("already belongs to account", StringComparison.Ordinal));
        // Typing the principal name still finds its holder, never Fay.
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("held@corp.example"));

        // The user editor shows what was left out and who has it.
        var skipped = await SkippedAsync(fay.Id);
        Assert.Equal(
            [(IdentityField.PrincipalName, "held@corp.example"), (IdentityField.Email, "taken@corp.example")],
            skipped.OrderBy(s => s.Field).Select(s => (s.Field, s.Value.ToLowerInvariant())));
        Assert.All(skipped, s => Assert.Equal(("Active Directory", "holder"), (s.SourceLabel, Assert.Single(s.Holders))));

        // Once the holder lets go, it says so until the next sync takes the value and drops the note.
        await fixture.Factory.UpdateAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == holder.Id, Cancel);
            user.PrincipalName = null;
            await db.SaveChangesAsync(Cancel);
        });
        Assert.Empty(Assert.Single(await SkippedAsync(fay.Id), s => s.Field == IdentityField.PrincipalName).Holders);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("fay"));
        Assert.Equal("held@corp.example", (await UserAsync("fay")).PrincipalName);
        Assert.Equal([IdentityField.Email], (await SkippedAsync(fay.Id)).Select(s => s.Field).Order());

        // Without the directory link there's nothing to say any more, and linking again doesn't bring the old note back.
        var link = await fixture.Factory.QueryAsync(db => db.ExternalLogins.AsNoTracking().SingleAsync(l => l.UserId == fay.Id, Cancel));
        await fixture.Factory.UpdateAsync(db => db.ExternalLogins.Where(l => l.UserId == fay.Id).ExecuteDeleteAsync(Cancel));
        Assert.Empty(await SkippedAsync(fay.Id));
        await fixture.Factory.UpdateAsync(async db =>
        {
            (link.Id, link.Linked) = (0, DateTime.UtcNow.AddSeconds(1));
            db.ExternalLogins.Add(link);
            await db.SaveChangesAsync(Cancel);
        });
        Assert.Empty(await SkippedAsync(fay.Id));
    }

    private Task<IReadOnlyList<SkippedValue>> SkippedAsync(int userId) =>
        fixture.WithScopeAsync(s => SkippedValues.ForAsync(s.GetRequiredService<HomePortDb>(), userId, Cancel));

    [Fact]
    public async Task Managed_fields_follow_the_directory_even_when_it_empties_them_but_unmapped_ones_keep_what_an_admin_set()
    {
        await UseLdapAsync(ldap => ldap.Attributes.NotSynced = ["OtherEmails"]);
        AddPerson("gus", "Gus", "gus@corp.example", "gus@corp.example", "gus.other@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("gus"));
        var gus = await UserAsync("gus");
        await fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == gus.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.OtherEmails, "gus.admin@example.test"), Cancel));

        AddPerson("gus", null, null, "gus@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("gus"));

        var after = await fixture.ReloadAsync(gus.Id);
        Assert.Null(after.DisplayName);
        Assert.Null(after.PrincipalName);
        Assert.Equal("gus.admin@example.test", after.OtherEmails);
        Assert.Equal("gus", after.NameToShow);
    }

    [Fact]
    public async Task Managed_fields_are_read_only_for_their_owner_and_for_admins_and_local_ones_stay_editable()
    {
        await UseLdapAsync(ldap => ldap.Attributes.NotSynced = ["DisplayName"]);
        AddPerson("hal", "Hal", "hal@corp.example", "hal@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("hal"));
        var hal = await UserAsync("hal");
        var local = await fixture.AddUserAsync("local-ivy", "Ivy-pass-1", email: "ivy@example.test");
        var admin = await fixture.AddUserAsync("attr-admin", null, GroupLevels.Admin);
        using var own = await fixture.Factory.SignedInClientAsync(hal);
        using var byAdmin = await fixture.Factory.SignedInClientAsync(admin);

        (await PutAsync(own, $"/api/v2/users/{hal.Id}", new { email = "hal.new@example.test" }))
            .AssertError(HttpStatusCode.Conflict, "Email comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.");
        (await PutAsync(byAdmin, $"/api/v2/users/{hal.Id}", new { username = "hal2" }))
            .AssertError(HttpStatusCode.Conflict, "User name comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.");
        // A form sending the values back as they are changes nothing and is fine.
        (await PutAsync(own, $"/api/v2/users/{hal.Id}", new { username = "hal", email = "hal@corp.example" })).AssertSuccess("User info updated");
        (await PutAsync(byAdmin, $"/api/v2/users/{local.Id}", new { email = "ivy.new@example.test" })).AssertSuccess("User info updated");

        await fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var managed = await UserIdentity.ManagedFieldsAsync(db, hal.Id, Cancel);
            Assert.Equal([IdentityField.Username, IdentityField.PrincipalName, IdentityField.Email, IdentityField.OtherEmails], managed.Keys.Order());
            Assert.All(managed.Values, m => Assert.Equal("Active Directory", m.SourceLabel));
            Assert.Empty(await UserIdentity.ManagedFieldsAsync(db, local.Id, Cancel));

            Assert.NotNull(await UserRules.CheckEmailChangeAsync(db, null, hal.Id, Cancel));
            Assert.Null(await UserRules.CheckEmailChangeAsync(db, null, local.Id, Cancel));
            var row = await db.Users.SingleAsync(u => u.Id == hal.Id, Cancel);
            var changed = new List<string>();
            Assert.NotNull(await UserIdentityEdits.SetPrincipalNameAsync(db, row, "hal.other@corp.example", changed, Cancel));
            Assert.NotNull(await UserIdentityEdits.SetOtherEmailsAsync(db, row, ["hal.x@example.test"], changed, Cancel));
            // The display name isn't read from the directory here, so it stays HomePort's to edit.
            Assert.Null(await UserIdentityEdits.SetDisplayNameAsync(db, row, "Hal from HomePort", changed, Cancel));
            Assert.Equal(["display name"], changed);
            return true;
        });

        // With the directory off, nothing is managed any more.
        await UseLdapAsync(ldap => ldap.Enabled = false);
        Assert.Empty(await fixture.WithScopeAsync(s => UserIdentity.ManagedFieldsAsync(s.GetRequiredService<HomePortDb>(), hal.Id, Cancel)));
    }

    [Fact]
    public async Task New_and_changed_accounts_cant_take_another_accounts_principal_name_or_address_but_may_take_an_other_address()
    {
        await UseLocalAsync();
        await fixture.AddUserAsync("jo", null, email: "jo@example.test", change: u => (u.PrincipalName, u.OtherEmails) = ("jo@corp.example", "jo.alt@example.test"));
        var other = await fixture.AddUserAsync("kim", null);
        var admin = await fixture.AddUserAsync("attr-admin2", null, GroupLevels.Admin);
        using var client = await fixture.Factory.SignedInClientAsync(admin);

        (await PostAsync(client, "/api/v2/users", new { username = "jo@corp.example", password = "pw", email = "x@example.test" })).AssertError(HttpStatusCode.Conflict, "Username: jo@corp.example or Email: x@example.test is already taken");
        (await PutAsync(client, $"/api/v2/users/{other.Id}", new { email = "jo@example.test" })).AssertError(HttpStatusCode.Conflict, "Email: jo@example.test is already taken");
        (await PutAsync(client, $"/api/v2/users/{other.Id}", new { email = "jo.alt@example.test" })).AssertSuccess("User info updated");
    }

    [Fact]
    public async Task The_scheduled_refresh_updates_linked_accounts_with_the_lookup_account()
    {
        await UseLdapAsync(ldap => ldap.BindUsername = "svc-lookup@corp.test");
        fixture.Ldap.Accounts["svc-lookup@corp.test"] = "Lookup-pass-1";
        await fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Lookup-pass-1", Cancel);
            return true;
        });
        AddPerson("lou", "Lou", "lou@corp.example", "lou@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("lou"));
        AddPerson("lou", "Louise", "lou@corp.example", "lou@corp.example");

        var result = await fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>().RefreshAsync(Cancel);

        Assert.True(result.Updated >= 1);
        Assert.False(result.Stopped);
        Assert.Equal("Louise", (await UserAsync("lou")).DisplayName);
        Assert.Contains(fixture.Ldap.Binds, b => b.Name == "svc-lookup@corp.test" && b.Lookup?.LoginName == "lou" && b.Lookup.IncludePhoto == false);
    }

    [Fact]
    public async Task A_linked_account_missing_its_directory_id_is_backfilled_even_when_no_attributes_are_mapped()
    {
        await UseLdapAsync(ldap =>
        {
            ldap.BindUsername = "svc-ids@corp.test";
            ldap.Attributes.NotSynced = [.. Enum.GetNames<IdentityField>()];
        });
        fixture.Ldap.Accounts["svc-ids@corp.test"] = "Lookup-pass-1";
        await fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Lookup-pass-1", Cancel);
            return true;
        });
        var id = Guid.NewGuid();
        AddPerson("id-linked", "Linked", "linked@corp.example", "linked@corp.example");
        fixture.Ldap.People["id-linked"] = fixture.Ldap.People["id-linked"] with { DirectoryObjectId = id };
        var unlinked = await fixture.AddUserAsync("id-unlinked", null);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("id-linked"));
        var linked = await UserAsync("id-linked");
        await fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == linked.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, (Guid?)null), Cancel));

        var service = fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>();
        Assert.Equal(new DirectoryAttributeRefreshResult(1), await service.BackfillMissingAsync(Cancel));
        Assert.Equal(id, (await fixture.ReloadAsync(linked.Id)).DirectoryObjectId);
        Assert.Null((await fixture.ReloadAsync(unlinked.Id)).DirectoryObjectId);
        Assert.Equal(new DirectoryAttributeRefreshResult(0), await service.BackfillMissingAsync(Cancel));
        Assert.Contains(fixture.Ldap.Binds, b => b.Name == "svc-ids@corp.test" && b.Lookup?.LoginName == "id-linked" && !b.Lookup.IncludePhoto);
        Assert.DoesNotContain(fixture.Ldap.Binds, b => b.Lookup?.LoginName == "id-unlinked");
    }

    [Fact]
    public async Task A_directory_id_backfill_never_replaces_an_existing_id_or_takes_another_accounts_id()
    {
        await UseLdapAsync(ldap => ldap.BindUsername = "svc-ids-collision@corp.test");
        fixture.Ldap.Accounts["svc-ids-collision@corp.test"] = "Lookup-pass-1";
        await fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Lookup-pass-1", Cancel);
            return true;
        });
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        AddPerson("id-first", "First", "first@corp.example", "first@corp.example");
        AddPerson("id-second", "Second", "second@corp.example", "second@corp.example");
        fixture.Ldap.People["id-first"] = fixture.Ldap.People["id-first"] with { DirectoryObjectId = firstId };
        fixture.Ldap.People["id-second"] = fixture.Ldap.People["id-second"] with { DirectoryObjectId = secondId };
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("id-first"));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("id-second"));
        var first = await UserAsync("id-first");
        var second = await UserAsync("id-second");
        await fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == first.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, (Guid?)null), Cancel));
        fixture.Ldap.People["id-first"] = fixture.Ldap.People["id-first"] with { DirectoryObjectId = secondId };
        fixture.Ldap.People["id-second"] = fixture.Ldap.People["id-second"] with { DirectoryObjectId = Guid.NewGuid() };

        var service = fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>();
        Assert.Equal(new DirectoryAttributeRefreshResult(0), await service.BackfillMissingAsync(Cancel));
        Assert.Null((await fixture.ReloadAsync(first.Id)).DirectoryObjectId);
        Assert.Equal(secondId, (await fixture.ReloadAsync(second.Id)).DirectoryObjectId);
    }

    [Fact]
    public async Task A_manual_refresh_counts_an_id_only_update_when_mapped_attributes_are_unchanged()
    {
        await UseLdapAsync(ldap =>
        {
            ldap.BaseDn = "DC=count,DC=corp,DC=test";
            ldap.BindUsername = "svc-ids-count@corp.test";
        });
        fixture.Ldap.Accounts["svc-ids-count@corp.test"] = "Lookup-pass-1";
        await fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Lookup-pass-1", Cancel);
            return true;
        });
        var id = Guid.NewGuid();
        AddPerson("id-count", "Counted", "count@corp.example", "count@corp.example");
        fixture.Ldap.People["id-count"] = fixture.Ldap.People["id-count"] with { DirectoryObjectId = id };
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("id-count"));
        var user = await UserAsync("id-count");
        var service = fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>();
        await service.RefreshAsync(Cancel);
        await fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, (Guid?)null), Cancel));

        Assert.Equal(new DirectoryAttributeRefreshResult(1), await service.RefreshAsync(Cancel));
        Assert.Equal(id, (await fixture.ReloadAsync(user.Id)).DirectoryObjectId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_directory_id_backfill_refuses_a_link_removed_or_changed_after_the_lookup(bool replace)
    {
        var user = await fixture.AddUserAsync("id-link-race-" + (replace ? "changed" : "removed"), null);
        var link = new IdentityLink(DirectoryIdentity.Provider, "directory:test", "original");
        await fixture.Factory.UpdateAsync(db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = link.Provider, Issuer = link.Issuer, Subject = link.Subject, UserId = user.Id });
            return db.SaveChangesAsync(Cancel);
        });
        await fixture.Factory.UpdateAsync(db =>
        {
            var row = db.ExternalLogins.Single(l => l.UserId == user.Id);
            if (replace)
            {
                row.Subject = "changed";
            }
            else
            {
                db.ExternalLogins.Remove(row);
            }
            return db.SaveChangesAsync(Cancel);
        });
        var scopes = fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>();

        Assert.False(await DirectoryObjectIds.BackfillAsync(scopes, user.Id, link, Guid.NewGuid(), NullLogger.Instance, Cancel));
        Assert.Null((await fixture.ReloadAsync(user.Id)).DirectoryObjectId);
    }

    [Fact]
    public async Task The_portal_shows_the_display_name_and_falls_back_to_the_user_name()
    {
        var named = await fixture.AddUserAsync("mia", null, change: u => u.DisplayName = "Mia Example");
        var plain = await fixture.AddUserAsync("ned", null);
        using var namedClient = await fixture.Factory.SignedInClientAsync(named);
        using var plainClient = await fixture.Factory.SignedInClientAsync(plain);

        var namedPage = await namedClient.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var plainPage = await plainClient.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("<p class=\"hp-usermenu-name\">Mia Example</p>", namedPage, StringComparison.Ordinal);
        Assert.Contains("<p class=\"hp-usermenu-name\">ned</p>", plainPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_user_attributes_page_shows_the_directorys_defaults_to_admins_only()
    {
        await UseLdapAsync();
        using var admin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("page-admin", null, GroupLevels.Admin));
        using var coAdmin = await fixture.Factory.SignedInClientAsync(await fixture.AddUserAsync("page-coadmin", null, GroupLevels.CoAdmin));

        using var allowed = await admin.GetAsync(new Uri("/admin/profiles", UriKind.Relative), Cancel);
        using var coAdminPage = await coAdmin.GetAsync(new Uri("/admin/profiles", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var html = await allowed.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("Active Directory (LDAP)", html, StringComparison.Ordinal);
        Assert.Contains("userPrincipalName", html, StringComparison.Ordinal);
        // Co-Admins see the page for the pictures, without the attributes.
        var coAdminHtml = await coAdminPage.Content.ReadAsStringAsync(Cancel);
        Assert.Equal(HttpStatusCode.OK, coAdminPage.StatusCode);
        Assert.DoesNotContain("userPrincipalName", coAdminHtml, StringComparison.Ordinal);
        Assert.Contains("Only admins can see and change user attributes.", coAdminHtml, StringComparison.Ordinal);
        Assert.Contains(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == "/admin/profiles#attributes" && i.MaxLevel == GroupLevels.Admin);
    }

    [Fact]
    public async Task The_users_page_refuses_changing_or_clearing_a_managed_email_or_username()
    {
        await UseLdapAsync();
        AddPerson("ola", "Ola", "ola@corp.example", "ola@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ola"));
        var ola = await UserAsync("ola");
        var local = await fixture.AddUserAsync("local-pia", null, email: "pia@example.test");
        var admin = await fixture.AddUserAsync("users-page-admin", null, GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);

        async Task<string?> SaveAsync(User user, Action<UserForm> change)
        {
            var form = UserForm.From(user);
            change(form);
            return await fixture.WithScopeAsync(async s =>
            {
                var db = s.GetRequiredService<HomePortDb>();
                return (await Web.Admin.AdminWrite.RunAsync(db, () => UserFormSave.UpdateAsync(
                    db, s.GetRequiredService<Web.Mail.MailOutbox>(), caller, user.Id, form, TimeProvider.System, Cancel), Cancel))?.Message;
            });
        }

        Assert.Equal("Email comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.", await SaveAsync(ola, f => f.Email = " "));
        Assert.Equal("Email comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.", await SaveAsync(ola, f => f.Email = "ola.new@example.test"));
        Assert.Equal("User name comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.", await SaveAsync(ola, f => f.Username = "ola2"));
        Assert.Equal("Display name comes from Active Directory and can't be changed in HomePort. Change it in Active Directory.", await SaveAsync(ola, f => f.DisplayName = "Not Ola"));
        // Saving the dialog as it opened (the managed values sent back) is fine.
        Assert.Null(await SaveAsync(ola, f => f.Locked = true));
        Assert.Equal(("ola", "ola@corp.example", "Ola", true), ((await UserAsync("ola")).Username, (await UserAsync("ola")).Email, (await UserAsync("ola")).DisplayName, (await UserAsync("ola")).Locked));
        // A local account's fields stay editable.
        Assert.Null(await SaveAsync(local, f => (f.Email, f.DisplayName, f.OtherEmails) = (null, "Pia", "pia.alt@example.test\nPIA.ALT@example.test")));
        var pia = await fixture.ReloadAsync(local.Id);
        Assert.Equal(((string?)null, "Pia", "pia.alt@example.test"), (pia.Email, pia.DisplayName, pia.OtherEmails));
        // Their own other addresses get reset links, and this page never asks for the password.
        Assert.Equal("Change your own other email addresses on your profile page, where you confirm with your password.",
            await SaveAsync(admin, f => f.OtherEmails = "session.thief@example.test"));
        Assert.Null((await fixture.ReloadAsync(admin.Id)).OtherEmails);

        using var client = await fixture.Factory.SignedInClientAsync(admin);
        (await PutAsync(client, $"/api/v2/users/{ola.Id}", new { email = "" })).AssertError(HttpStatusCode.Conflict, "Email was set but empty");
        Assert.Equal("ola@corp.example", (await UserAsync("ola")).Email);
    }

    [Fact]
    public async Task A_local_user_edits_their_own_display_name_principal_name_and_other_addresses_on_the_account_page()
    {
        await UseLocalAsync();
        var user = await fixture.AddUserAsync("quin", "Quin-pass-1", email: "quin@example.test", change: u => u.OtherEmails = "quin.old@example.test");
        await fixture.AddUserAsync("quin-other", null, email: "taken.by.other@example.test");
        await fixture.Factory.UpdateAsync(db =>
        {
            db.AccountTokens.Add(new AccountToken { Purpose = AccountToken.ResetPurpose, TokenHash = "quin", UserId = user.Id, Email = "quin@example.test", SecurityStamp = user.SecurityStamp, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddMinutes(30) });
            return db.SaveChangesAsync(Cancel);
        });
        using var client = await fixture.Factory.SignedInClientAsync(user);
        var typed = "Quin.Home@example.test\nquin@example.test\ntaken.by.other@example.test";

        // Changing the other addresses takes the password again.
        foreach (var (password, message) in new[] { ("", "Enter your current password"), ("Wrong-pass-1", "isn&#x27;t right") })
        {
            using var refused = await PostProfileAsync(client, ("DisplayName", "Quin Example"), ("OtherEmails", typed), ("CurrentPassword", password));
            Assert.Contains(message, await refused.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }

        var unchanged = await fixture.ReloadAsync(user.Id);
        Assert.Equal(((string?)null, "quin.old@example.test"), (unchanged.DisplayName, unchanged.OtherEmails));

        using var saved = await PostProfileAsync(client, ("DisplayName", "Quin Example"), ("PrincipalName", "quin@corp.example"), ("OtherEmails", typed), ("CurrentPassword", "Quin-pass-1"));

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var html = await client.GetStringAsync(saved.Headers.Location!, Cancel);
        Assert.Contains("Your details were saved.", html, StringComparison.Ordinal);
        Assert.Contains("<h1 id=\"profile-name\">Quin Example</h1>", html, StringComparison.Ordinal);
        var after = await fixture.ReloadAsync(user.Id);
        // The primary address isn't repeated among the others, and another account's address is fine.
        Assert.Equal(("Quin Example", "quin@corp.example", "quin.home@example.test\ntaken.by.other@example.test"), (after.DisplayName, after.PrincipalName, after.OtherEmails));
        Assert.Contains(await AuditAsync("user.update"), a => a.UserId == user.Id && a.Detail!.Contains("display name, principal name, other emails", StringComparison.Ordinal));
        Assert.False(await fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AccountTokens.AnyAsync(t => t.UserId == user.Id, Cancel)));

        // Sending the same addresses back doesn't need the password.
        using var renamed = await PostProfileAsync(client, ("DisplayName", "Quin"), ("PrincipalName", "quin@corp.example"), ("OtherEmails", "taken.by.other@example.test\r\nquin.home@example.test"));
        Assert.Equal(HttpStatusCode.Redirect, renamed.StatusCode);
        Assert.Equal("Quin", (await fixture.ReloadAsync(user.Id)).DisplayName);
    }

    [Fact]
    public async Task An_account_without_a_password_cant_change_its_own_other_addresses()
    {
        await UseLocalAsync();
        var user = await fixture.AddUserAsync("sso-only", null, change: u => u.OtherEmails = "sso.only@example.test");
        using var client = await fixture.Factory.SignedInClientAsync(user);

        using var refused = await PostProfileAsync(client, ("OtherEmails", "attacker@example.test"), ("CurrentPassword", "anything"));

        Assert.Contains("Your account has no password to confirm this with", await refused.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal("sso.only@example.test", (await fixture.ReloadAsync(user.Id)).OtherEmails);
    }

    [Fact]
    public async Task Managed_fields_show_read_only_with_their_source_on_the_account_page_and_a_crafted_post_changes_nothing()
    {
        await UseLdapAsync();
        AddPerson("rae", "Rae Example", "rae@corp.example", "rae@corp.example", "rae.other@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("rae"));
        var rae = await UserAsync("rae");
        using var client = await fixture.Factory.SignedInClientAsync(rae);

        var html = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Cancel);

        Assert.Contains("From Active Directory", html, StringComparison.Ordinal);
        Assert.Matches("<input id=\"profile-principal-name\" value=\"rae@corp.example\" readonly", html);
        Assert.DoesNotContain("name=\"PrincipalName\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Save</button>", html, StringComparison.Ordinal);

        using var crafted = await PostProfileAsync(client, ("DisplayName", "Someone Else"), ("PrincipalName", "else@corp.example"), ("OtherEmails", "else@example.test"));
        var after = await fixture.ReloadAsync(rae.Id);
        Assert.Equal(("Rae Example", "rae@corp.example", "rae.other@corp.example"), (after.DisplayName, after.PrincipalName, after.OtherEmails));
    }

    [Fact]
    public async Task Other_addresses_too_long_together_are_refused_by_edits_and_kept_out_by_sync_never_cut_short()
    {
        // 420 valid addresses of about 250 characters: over the 100,000-character bound.
        static string Long(int i) => $"u{i}{new string('x', 50)}@{new string('a', 60)}.{new string('b', 60)}.{new string('c', 60)}.example.test";
        var addresses = Enumerable.Range(1, 420).Select(Long).ToArray();
        Assert.All(addresses, a => Assert.InRange(a.Length, 240, 254));

        await UseLdapAsync();
        AddPerson("sid", "Sid", "sid@corp.example", "sid@corp.example", "sid.other@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("sid"));
        AddPerson("sid", "Sid", "sid@corp.example", "sid@corp.example", addresses);
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("sid"));
        var sid = await UserAsync("sid");
        Assert.Equal("sid.other@corp.example", sid.OtherEmails);
        Assert.Contains(await AuditAsync("user.attributes-refused"), a => a.UserId == sid.Id && a.Detail!.Contains("kept the old ones", StringComparison.Ordinal));

        var local = await fixture.AddUserAsync("tia", null);
        var error = await fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var row = await db.Users.SingleAsync(u => u.Id == local.Id, Cancel);
            return await UserIdentityEdits.SetOtherEmailsAsync(db, row, addresses, [], Cancel);
        });
        Assert.NotNull(error);
        Assert.Contains("HomePort keeps at most 100000", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_lookup_bind_happens_once_per_scheduled_refresh()
    {
        await UseLdapAsync(ldap => ldap.BindUsername = "svc-stale@corp.test");
        await fixture.SaveAsync(HomePort.Web.Users.Avatars.AvatarSettings.Section, new HomePort.Web.Users.Avatars.AvatarSettings());
        AddPerson("uma", "Uma", "uma@corp.example", "uma@corp.example");
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("uma"));
        int StaleBinds()
        {
            lock (fixture.Ldap.Binds)
            {
                return fixture.Ldap.Binds.Count(b => b.Name == "svc-stale@corp.test");
            }
        }

        var before = StaleBinds();
        await HomePort.Web.Users.Avatars.AvatarRefreshService.RunDirectoryRefreshAsync(
            fixture.Factory.Services.GetRequiredService<HomePort.Web.Users.Avatars.AvatarSync>(),
            fixture.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>(),
            Cancel);

        Assert.Equal(1, StaleBinds() - before);
    }

    [Fact]
    public async Task Identifiers_compare_with_one_unicode_aware_rule_for_collisions_and_sign_in()
    {
        await UseLocalAsync();
        var anne = await fixture.AddUserAsync("anne-u", "Anne-pass-1", change: u => u.PrincipalName = "Änne@example.test");
        var other = await fixture.AddUserAsync("anne-other", null);
        await fixture.AddUserAsync("olaf-u", "Olaf-pass-1", change: u => u.PrincipalName = "Ölaf@corp.example");
        // Data from before this rule: two accounts sharing an address that only differs in a non-ASCII letter's case.
        await fixture.AddUserAsync("unal-a", "Unal-pass-1", change: u => u.PrincipalName = "Ünal@x.example");
        await fixture.AddUserAsync("unal-b", "Unal-pass-2", email: "ünal@x.example");

        var refusals = await fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var row = await db.Users.SingleAsync(u => u.Id == other.Id, Cancel);
            return new[]
            {
                await UserIdentityEdits.SetPrincipalNameAsync(db, row, "änne@example.test", [], Cancel),
                await UserIdentityEdits.SetPrincipalNameAsync(db, row, "A\u0308NNE@example.test", [], Cancel),
                await UserRules.CheckUsernameAsync(db, "ÄNNE@EXAMPLE.TEST", other.Id, Cancel),
            };
        });

        Assert.All(refusals, error => Assert.Contains("is already taken", error!.Message, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("ölaf@CORP.example", "Olaf-pass-1"));
        Assert.Equal(HttpStatusCode.OK, await SignInAsync("A\u0308nne@example.test", "Anne-pass-1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("Ünal@x.example", "Unal-pass-1"));
        Assert.Equal("Änne@example.test", (await fixture.ReloadAsync(anne.Id)).PrincipalName);
    }

    [Fact]
    public async Task Accounts_whose_names_only_differ_in_how_an_accent_is_written_both_sign_in_and_admins_see_them()
    {
        await UseLocalAsync();
        var one = await fixture.AddUserAsync("Re\u0301mi", "Remi-pass-1", change: u => u.PrincipalName = "re\u0301mi@corp.example");
        var two = await fixture.AddUserAsync("R\u00e9mi", "Remi-pass-2", change: u => u.PrincipalName = "r\u00e9mi@corp.example");
        var single = await fixture.AddUserAsync("Noe\u0308l", "Noel-pass-1");

        // By user name as saved, by user name in other letters, and by principal name.
        foreach (var (name, password) in new[]
        {
            ("Re\u0301mi", "Remi-pass-1"), ("RE\u0301MI", "Remi-pass-1"), ("re\u0301mi@corp.example", "Remi-pass-1"),
            ("R\u00e9mi", "Remi-pass-2"), ("R\u00c9MI", "Remi-pass-2"), ("r\u00e9mi@corp.example", "Remi-pass-2"),
            ("Noe\u0308l", "Noel-pass-1"), ("no\u00ebl", "Noel-pass-1"),
        })
        {
            Assert.Equal(HttpStatusCode.OK, await SignInAsync(name, password));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync("R\u00c9MI", "Remi-pass-1"));

        var alike = await fixture.WithScopeAsync(s => AccountLookup.WrittenDifferentlyAsync(s.GetRequiredService<HomePortDb>(), Cancel));
        var set = Assert.Single(alike, set => set.Exists(user => user.Id == one.Id));
        Assert.Equal([(one.Id, "Re\u0301mi"), (two.Id, "R\u00e9mi")], set);
        Assert.DoesNotContain(alike, other => other.Exists(user => user.Id == single.Id));
    }

    private static async Task<HttpResponseMessage> PostProfileAsync(HttpClient client, params (string Key, string Value)[] fields)
    {
        var url = new Uri("/account", UriKind.Relative);
        var html = await client.GetStringAsync(url, Cancel);
        return await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), url, html, "profile-details", fields);
    }

    private async Task UseLocalAsync() =>
        await fixture.SaveAsync(LdapSettings.Section, new LdapSettings());

    private async Task UseLdapAsync(Action<LdapSettings>? change = null)
    {
        var ldap = new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        change?.Invoke(ldap);
        await fixture.SaveAsync(LdapSettings.Section, ldap);
    }

    private void AddPerson(string sam, string? displayName, string? upn, string? mail, params string[] otherMailboxes)
    {
        fixture.Ldap.Accounts[sam + "@corp.test"] = Password;
        fixture.Ldap.People[sam] = new LdapPerson(mail, displayName, null, Values: new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["sAMAccountName"] = [sam],
            ["displayName"] = displayName is null ? [] : [displayName],
            ["userPrincipalName"] = upn is null ? [] : [upn],
            ["mail"] = mail is null ? [] : [mail],
            ["otherMailbox"] = otherMailboxes,
        });
    }

    private async Task<HttpStatusCode> SignInAsync(string name, string password = Password)
    {
        using var response = await SigninFixture.CompatLoginAsync(fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", name), ("password", password));
        return response.StatusCode;
    }

    private Task<User> UserAsync(string username) =>
        fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == username, Cancel));

    private Task<List<AuditEntry>> AuditAsync(string action) =>
        fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking().Where(a => a.Action == action).ToListAsync(Cancel));
}
