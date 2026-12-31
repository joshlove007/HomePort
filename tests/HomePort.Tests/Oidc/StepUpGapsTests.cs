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
        var (stored, _) = await OidcAdminActions.SavedProviderAsync(_test.Scopes, "keycloak", Ct);

        // Saving it unchanged asks for nothing.
        Assert.Null(await SaveProviderAsync(caller, stored, null));
        // With nothing to confirm with yet it stops; with a password they confirm first; with a code that's asked for.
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
    public async Task Linking_a_sign_in_to_an_admin_needs_a_ticket_that_works_once_for_that_session()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var caller = await CallerAsync(admin);

        using (var bare = await client.GetAsync(new Uri("oidc/keycloak/link", UriKind.Relative), Ct))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, bare.StatusCode);
        }

        Assert.Equal((null, SignInProof.NothingYet), await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", null, "/admin/oidc", Ct));
        GavePassword(admin, caller);
        var (url, refused) = await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", null, "/admin/oidc", Ct);
        Assert.Null(refused);
        using (var linked = await client.GetAsync(new Uri(url!.TrimStart('/'), UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
            Assert.StartsWith(FakeIdp.Issuer, linked.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        }

        using (var again = await client.GetAsync(new Uri(url.TrimStart('/'), UriKind.Relative), Ct))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
        }

        Assert.Contains(OidcLinkTickets.AuditAction, await ActionsAsync());

        // With a code set up, it's asked for.
        Forget(caller);
        await GiveCodeAsync(admin);
        Assert.NotNull((await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", null, "/admin/oidc", Ct)).Refused);
        Assert.Null((await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", Code(), "/admin/oidc", Ct)).Refused);
    }

    [Theory]
    [InlineData(GroupLevels.User, true)]
    [InlineData(GroupLevels.Admin, false)]
    public async Task Every_link_starts_with_a_ticket_from_the_page(int group, bool required)
    {
        await _test.ConfigureAsync();
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = required }, Ct);
        }

        var person = await _test.AddUserAsync("sam", group);
        using var client = await _test.SignedInClientAsync(person);

        using (var bare = await client.GetAsync(new Uri("oidc/keycloak/link?rd=%2F", UriKind.Relative), Ct))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, bare.StatusCode);
            Assert.False(bare.Headers.Contains("Set-Cookie"));
        }

        // An Admin confirms it, also while no second step is asked for: here with a sign-in just now.
        var (url, _) = await OidcLinkTickets.StartAsync(_test.Scopes, await CallerAsync(person), "keycloak", null, "/", Ct);
        using var linked = await client.GetAsync(new Uri(url!.TrimStart('/'), UriKind.Relative), Ct);
        Assert.StartsWith(FakeIdp.Issuer, linked.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(group == GroupLevels.Admin, (await ActionsAsync()).Contains(OidcLinkTickets.AuditAction));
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
            var (url, _) = await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", null, "/account", Ct);
            using var start = await client.GetAsync(new Uri(url!.TrimStart('/'), UriKind.Relative), Ct);
            started.Add(start.Headers.Location!);
        }

        foreach (var authorizeUrl in started)
        {
            var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizeUrl.Query)["state"];
            using var back = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={state}", UriKind.Relative), Ct);
            Assert.Equal("/account", back.Headers.Location?.OriginalString);
        }
    }

    [Fact]
    public void A_ticket_is_only_for_its_own_session_and_provider()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.False(OidcLinkTickets.Take(cache, "made-up", "session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, null, "session", "keycloak"));

        // Someone else's session or another provider can't use it, and doesn't use it up either.
        var ticket = OidcLinkTickets.Issue(cache, "session", "keycloak");
        Assert.False(OidcLinkTickets.Take(cache, ticket, "other-session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "google"));
        Assert.True(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));

        // The provider couldn't be reached: the link gives it back, once more for the same session only.
        OidcLinkTickets.GiveBack(cache, ticket);
        Assert.False(OidcLinkTickets.Take(cache, ticket, "other-session", "keycloak"));
        Assert.True(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));
        Assert.False(OidcLinkTickets.Take(cache, ticket, "session", "keycloak"));
    }

    [Fact]
    public async Task A_link_that_cant_reach_the_provider_keeps_its_ticket_and_try_again_repeats_it()
    {
        await _test.ConfigureAsync();
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var caller = await CallerAsync(admin);
        GavePassword(admin, caller);
        var (url, _) = await OidcLinkTickets.StartAsync(_test.Scopes, caller, "keycloak", null, "/admin/oidc", Ct);
        var link = new Uri(url!.TrimStart('/'), UriKind.Relative);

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
        var (admin, caller) = await AdminAsync();
        GavePassword(admin, caller);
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
            var ticket = OidcLinkTickets.Issue(cache, "session", "keycloak");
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
    public void The_single_sign_on_page_asks_to_confirm_only_what_the_server_asks_for()
    {
        var stored = new OidcSettings { GroupMappings = new() { ["Staff"] = GroupLevels.PowerUser } };
        var form = JsonSerializer.Deserialize<OidcSettings>(JsonSerializer.Serialize(stored))!;
        var rows = GroupMappingRows.From(form.GroupMappings);
        Assert.False(OidcAdmin.ChangesPrivilege(stored, form, rows));

        // Where sign-in goes first decides nobody's access.
        form.AutoRedirect = !form.AutoRedirect;
        Assert.False(OidcAdmin.ChangesPrivilege(stored, form, rows));

        // A new mapping does, and the check leaves the form as it was.
        rows.Add(new GroupMappingRow { Source = "Everyone", GroupId = GroupLevels.Admin });
        Assert.True(OidcAdmin.ChangesPrivilege(stored, form, rows));
        Assert.Single(form.GroupMappings!);
        rows.RemoveAt(rows.Count - 1);
        form.AutoCreateUsers = !form.AutoCreateUsers;
        Assert.True(OidcAdmin.ChangesPrivilege(stored, form, rows));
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
        Assert.Null(await ConfirmAsync(user.Id, new UserForm { GroupId = GroupLevels.Admin, ConfirmCode = Code() }));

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
        Assert.StartsWith("This is your last way to confirm", await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, link.Id, Ct), StringComparison.Ordinal);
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
    private void GavePassword(User user, CurrentUser caller) => SignInProof.RememberPassword(_test.App.Services, caller.SessionId!, user.SecurityStamp);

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
