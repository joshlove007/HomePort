using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>
/// What can stand in for a HomePort code is itself confirmed (issue #257): changing a sign-in provider or who single
/// sign-on lets in, linking a sign-in to an admin, making an admin, and setting up a code while single sign-on could count.
/// </summary>
public sealed class StepUpGapsTests : IDisposable
{
    private const string Totp32 = "JBSWY3DPEHPK3PXP";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Changing_a_provider_needs_a_second_factor_and_is_recorded()
    {
        await _test.ConfigureAsync();
        var (admin, caller) = await AdminAsync();
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow.AddHours(-1)), Ct));
        var (stored, _) = await OidcAdminActions.SavedProviderAsync(_test.Scopes, "keycloak", Ct);

        // Saving it unchanged asks for nothing.
        Assert.Null(await SaveProviderAsync(caller, stored, null));
        // With nothing to confirm with yet, and signed in a while ago, it stops; with a password they confirm first; with a code that's asked for.
        stored.Name = "Before a code";
        Assert.Equal(SignInProof.NothingYet, await SaveProviderAsync(caller, stored, null));
        GavePassword(admin, caller);
        Assert.Null(await SaveProviderAsync(caller, stored, null));
        Forget(caller);
        stored.ClientId = "someone-elses-client";
        await GiveCodeAsync(admin);
        Assert.StartsWith("That code didn't work", await SaveProviderAsync(caller, stored, null), StringComparison.Ordinal);
        Assert.Null(await SaveProviderAsync(caller, stored, Code()));

        Assert.Equal("someone-elses-client", (await OidcAdminActions.SavedProviderAsync(_test.Scopes, "keycloak", Ct)).Stored.ClientId);
        Assert.Contains(OidcAdminActions.ProviderAction, await ActionsAsync());
    }

    /// <summary>Signing out is no advice for somebody who may not get back in.</summary>
    [Theory]
    [InlineData("oidc", true)]
    [InlineData("oidc.keycloak", true)]
    [InlineData("ldap", false)]
    [InlineData(null, false)]
    public async Task Nobody_is_told_to_sign_out_while_their_sign_in_cant_be_read(string? section, bool stay)
    {
        await _test.ConfigureAsync();
        var (admin, caller) = await AdminAsync();
        await _test.WithDbAsync(async db =>
        {
            await db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow.AddHours(-1)), Ct);
            if (!await db.ExternalLogins.AnyAsync(l => l.UserId == admin.Id, Ct))
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-admin", UserId = admin.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            }

            if (section is not null)
            {
                await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
                db.Settings.Add(new SettingsSection { Name = section, Json = "{", Updated = DateTime.UtcNow.AddDays(-1) });
            }

            return await db.SaveChangesAsync(Ct);
        });

        await using var scope = _test.Scopes.CreateAsyncScope();
        var offer = await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct);
        Assert.Equal(stay, offer.StaySignedIn);
        Assert.Equal(stay, offer.Missing == SignInProof.StaySignedInWords);
        Assert.DoesNotContain("sign out and in", SignInProof.StaySignedInWords, StringComparison.OrdinalIgnoreCase);

        // The same for a directory account, when it's the directory.
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.AuthSource, "ldap"), Ct));
        Assert.Equal(section is not null, await SignInProof.StaysSignedInAsync(scope.ServiceProvider, caller, Ct));
    }

    /// <summary>Nor for somebody whose HomePort password doesn't count while the directory's settings can't be read.</summary>
    [Theory]
    [InlineData(GroupLevels.User, true, false, true)]
    [InlineData(GroupLevels.User, false, false, false)]
    [InlineData(GroupLevels.Admin, true, false, false)]
    [InlineData(GroupLevels.Admin, true, true, true)]
    public async Task Nobody_is_told_to_sign_out_while_their_own_password_is_refused(int group, bool damaged, bool localAccount, bool stay)
    {
        await _test.ConfigureAsync();
        var person = await _test.AddUserAsync("robin", group);
        using var client = await _test.SignedInClientAsync(person);
        await _test.WithDbAsync(async db =>
        {
            await db.Users.Where(u => u.Id == person.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, "synthetic-hash"), Ct);
            await db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow.AddHours(-1)), Ct);
            if (localAccount)
            {
                db.Users.Add(new User { Username = "local", GroupId = GroupLevels.Admin, IsLocalAccount = true, SecurityStamp = "local" });
            }

            if (damaged)
            {
                await db.Settings.Where(s => s.Name == "ldap").ExecuteDeleteAsync(Ct);
                db.Settings.Add(new SettingsSection { Name = "ldap", Json = "{", Updated = DateTime.UtcNow });
            }

            return await db.SaveChangesAsync(Ct);
        });
        var caller = await CallerAsync(person);

        await using var scope = _test.Scopes.CreateAsyncScope();
        var offer = await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct);
        // Where the password counts, it's what they confirm with.
        Assert.Equal((stay, !stay), (offer.StaySignedIn, offer.Password));
        Assert.Equal(stay, await SignInProof.StaysSignedInAsync(scope.ServiceProvider, caller, Ct));
    }

    [Fact]
    public async Task Letting_more_people_in_needs_a_second_factor_and_one_confirmation_covers_the_whole_save()
    {
        await _test.ConfigureAsync();
        var (admin, caller) = await AdminAsync();
        await GiveCodeAsync(admin);
        OidcSettings global;
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            global = (await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Ct)).Global;
        }
        global.GroupMappings = new() { ["Everyone"] = GroupLevels.Admin };

        Assert.StartsWith("That code didn't work", await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, global, new Confirmation(null), Ct), StringComparison.Ordinal);

        // Setting up SHIP saves a provider and the global settings: one code (it works once) covers both.
        var confirmation = new Confirmation(Code());
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, global, confirmation, Ct));
        global.UpdateGroupsOnLogin = !global.UpdateGroupsOnLogin;
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, global, confirmation, Ct));

        var actions = await ActionsAsync();
        Assert.Contains(OidcAdminActions.GlobalAction, actions);
        Assert.Contains(OidcAdminActions.AdminGroupsAction, actions);
    }

    [Fact]
    public async Task A_link_needs_a_ticket_from_the_page()
    {
        await _test.ConfigureAsync();
        var person = await _test.AddUserAsync("sam", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(person);

        using var bare = await client.GetAsync(new Uri("oidc/keycloak/link", UriKind.Relative), Ct);

        Assert.NotEqual(HttpStatusCode.Redirect, bare.StatusCode);
        Assert.False(bare.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Links_started_in_two_tabs_both_finish()
    {
        await _test.ConfigureAsync();
        var person = await _test.AddUserAsync("sam", GroupLevels.User);
        using var client = await _test.SignedInClientAsync(person);
        var caller = await CallerAsync(person);
        var started = new List<Uri>();
        for (var i = 0; i < 2; i++)
        {
            var ticket = OidcLinkTickets.Issue(_test.App.Services.GetRequiredService<IMemoryCache>(), caller.SessionId!, await _test.StampAsync(person.Id), "keycloak");
            using var start = await client.GetAsync(new Uri("oidc/keycloak/link?ticket=" + ticket, UriKind.Relative), Ct);
            started.Add(start.Headers.Location!);
        }

        foreach (var authorizeUrl in started)
        {
            var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizeUrl.Query)["state"];
            using var back = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={state}", UriKind.Relative), Ct);
            Assert.StartsWith("/account/security?signin=review&provider=keycloak&ticket=", back.Headers.Location?.OriginalString, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_ticket_works_once_for_its_own_session_and_provider_and_in_order()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.False(OidcLinkTickets.Take(cache, "made-up", "session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, null, "session", "keycloak"));

        // Someone else's session or another provider can't use it, and doesn't use it up either.
        var ticket = OidcLinkTickets.Issue(cache, "session", "stamp", "keycloak");
        Assert.False(OidcLinkTickets.Take(cache, ticket, "other-session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "google"));
        Assert.Null(OidcLinkTickets.AtProvider(cache, ticket, "session", "keycloak"));
        Assert.True(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));

        // The provider couldn't be reached: the link gives it back, once more for the same session only.
        OidcLinkTickets.GiveBack(cache, ticket, "other-session");
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));
        OidcLinkTickets.GiveBack(cache, ticket, "session");
        Assert.True(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));

        // Saved only after the provider answered, and once.
        Assert.Null(OidcLinkTickets.Finish(cache, ticket, "session"));
        var waiting = OidcLinkTickets.AtProvider(cache, ticket, "session", "keycloak")!;
        Assert.True(OidcLinkTickets.Answer(waiting, new OidcIdentity(FakeIdp.Issuer, "sub-sam", "sam", null, null, [])));
        Assert.False(OidcLinkTickets.Answer(waiting, new OidcIdentity(FakeIdp.Issuer, "sub-other", "other", null, null, [])));
        Assert.Null(OidcLinkTickets.Finish(cache, ticket, "other-session"));
        Assert.Equal("sub-sam", OidcLinkTickets.Finish(cache, ticket, "session")?.Identity?.Subject);
        Assert.Null(OidcLinkTickets.Finish(cache, ticket, "session"));
    }

    [Fact]
    public async Task A_link_that_cant_reach_the_provider_keeps_its_ticket_and_try_again_repeats_it()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var session = (await CallerAsync(admin)).SessionId!;
        var url = "/oidc/keycloak/link?ticket=" + OidcLinkTickets.Issue(
            _test.App.Services.GetRequiredService<IMemoryCache>(), session, await _test.StampAsync(admin.Id), "keycloak");
        var link = new Uri(url.TrimStart('/'), UriKind.Relative);

        _test.Idp.PlainHttpTokenEndpoint = true;
        using (var down = await client.GetAsync(link, Ct))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, down.StatusCode);
            var page = await down.Content.ReadAsStringAsync(Ct);
            Assert.Contains($"href=\"{HtmlEncoder.Default.Encode(url)}\">Try again</a>", page, StringComparison.Ordinal);
        }

        _test.Idp.PlainHttpTokenEndpoint = false;
        using (var back = await client.GetAsync(link, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
            Assert.StartsWith(FakeIdp.Issuer, back.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        }

        using var again = await client.GetAsync(link, Ct);
        Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
    }

    [Fact]
    public async Task A_page_opened_earlier_that_changes_only_the_auto_redirect_leaves_access_as_saved_now()
    {
        await _test.ConfigureAsync();
        var (_, caller) = await AdminAsync();
        await Confirmed.ForHoursAsync(_test.App.Services, caller, Ct);
        var loaded = await GlobalAsync();
        var form = await GlobalAsync();

        // Another tab turns off new accounts.
        var other = await GlobalAsync();
        other.AutoCreateUsers = false;
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, other, new Confirmation(null), Ct));

        // This tab, opened before that, only changes where sign-in goes first.
        form.AutoRedirect = true;
        form.AutoRedirectProvider = "keycloak";
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, form, loaded, new Confirmation(null), Ct));

        var saved = await GlobalAsync();
        Assert.False(saved.AutoCreateUsers);
        Assert.True(saved.AutoRedirect);

        // A change it did ask about is saved as sent.
        loaded = saved;
        form = await GlobalAsync();
        form.LinkExistingUsers = !form.LinkExistingUsers;
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, form, loaded, new Confirmation(null), Ct));
        Assert.Equal(form.LinkExistingUsers, (await GlobalAsync()).LinkExistingUsers);
    }

    [Fact]
    public async Task Two_requests_racing_on_one_ticket_get_through_once()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        for (var round = 0; round < 50; round++)
        {
            var ticket = OidcLinkTickets.Issue(cache, "session", "stamp", "keycloak");
            using var start = new Barrier(8);
            var takes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait(Ct);
                return OidcLinkTickets.Take(cache, ticket, "session", "keycloak");
            }, Ct)));
            Assert.Single(takes, taken => taken);
        }
    }

    [Fact]
    public async Task Making_someone_an_admin_on_the_users_page_needs_a_second_factor()
    {
        var (admin, caller) = await AdminAsync();
        var user = await _test.AddUserAsync("kid", GroupLevels.User);
        await GiveCodeAsync(admin);

        await using var scope = _test.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Assert.Null(await ConfirmAsync(user.Id, new UserForm { GroupId = GroupLevels.PowerUser }));
        Assert.Equal("stepup.code", (await ConfirmAsync(user.Id, new UserForm { GroupId = GroupLevels.CoAdmin }))?.Code);
        Assert.Equal("stepup.code", (await ConfirmAsync(null, new UserForm { GroupId = GroupLevels.Admin }))?.Code);
        await Confirmed.ForHoursAsync(_test.App.Services, caller, Ct);
        Assert.Null(await ConfirmAsync(user.Id, new UserForm { GroupId = GroupLevels.Admin }));

        Task<AdminError?> ConfirmAsync(int? id, UserForm form)
        {
            (form.Username, form.Email) = (user.Username, user.Email);
            return UserFormSave.GuardAsync(services, caller, id, form, () => Task.FromResult<AdminError?>(null), Ct);
        }

        // Outside the page a person has nowhere to confirm, so it's refused there.
        Assert.True(await UserFormSave.PromotionNeedsPageAsync(services, GroupLevels.User, GroupLevels.CoAdmin, Ct));
        Assert.False(await UserFormSave.PromotionNeedsPageAsync(services, GroupLevels.CoAdmin, GroupLevels.CoAdmin, Ct));
        Assert.False(await UserFormSave.PromotionNeedsPageAsync(services, GroupLevels.User, GroupLevels.PowerUser, Ct));
    }

    [Fact]
    public async Task Removing_your_last_way_to_confirm_needs_that_sign_in_to_count()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = admin.Id, Linked = DateTime.UtcNow.AddDays(-1) };
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(link);
            return await db.SaveChangesAsync(Ct);
        });
        await _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));
        _test.Idp.Claims["amr"] = new[] { "pwd", "mfa" };
        using var client = _test.Client();
        using (var signedIn = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        }

        var caller = await CallerAsync(admin);
        _test.Time.Offset = TimeSpan.FromHours(2);
        Assert.StartsWith("This is your last way to confirm", await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, link.Id, Ct, await _test.StampAsync(caller.Id)), StringComparison.Ordinal);
        Assert.True(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.Id == link.Id, Ct)));
    }

    private async Task<(User Admin, CurrentUser Caller)> AdminAsync()
    {
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        return (admin, await CallerAsync(admin));
    }

    private async Task<CurrentUser> CallerAsync(User user) =>
        new(user.Id, user.Username, user.GroupId, await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Ct)));

    // They gave their password in the tab for it (AccountChangesTests), and the ten minutes went by.
    private void GavePassword(User user, CurrentUser caller) => Confirmed.WithPassword(_test.App.Services, caller.SessionId!, user.SecurityStamp);

    private void Forget(CurrentUser caller) => _test.App.Services.GetRequiredService<IMemoryCache>().Remove("sign-in-proof:" + caller.SessionId);

    private async Task GiveCodeAsync(User user)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp32, Ct);
    }

    private Task<string?> SaveProviderAsync(CurrentUser caller, OidcProviderSettings settings, string? code) =>
        OidcAdminActions.SaveProviderAsync(_test.Scopes, caller, "keycloak", settings, SecretStore.Masked, new Confirmation(code), Ct);

    private Task<List<string>> ActionsAsync() => _test.WithDbAsync(db => db.AuditLog.Select(a => a.Action).ToListAsync(Ct));

    private async Task<OidcSettings> GlobalAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Ct);
    }

    private static string Code() => Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow));
}
