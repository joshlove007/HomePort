using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// The Users page's sign-in buttons (reset two-factor, link to directory, remove SSO links) as the page runs them:
/// through <see cref="AdminPage.RunAsCallerAsync"/>, so the caller is read again and checked on the server.
/// </summary>
public sealed class UserSignInsTests : IDisposable
{
    private const string DirectoryHost = "ldap://dc.example.test";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Only_admins_reset_two_factor_link_the_directory_or_remove_sso_links()
    {
        await SetUpDirectoryAndSsoAsync();
        var bob = await AddUserAsync("bob", GroupLevels.User);
        await GiveTwoFactorAndSsoAsync(bob);
        var coAdmin = await CallerAsync(await AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));

        foreach (var action in Actions(bob.Id))
        {
            Assert.Equal(UserSignIns.AdminOnly, (await RunAsync(coAdmin, action))?.Message);
        }

        Assert.True(await SecretExistsAsync(PasswordSignIn.TotpSecretName(bob.Id)));
        Assert.Equal(["keycloak"], await ProvidersAsync(bob.Id));

        foreach (var action in Actions(bob.Id))
        {
            Assert.Null(await RunAsync(admin, action));
        }

        Assert.False(await SecretExistsAsync(PasswordSignIn.TotpSecretName(bob.Id)));
        Assert.Equal([DirectoryIdentity.Provider], await ProvidersAsync(bob.Id));
        await _factory.UpdateAsync(async db =>
        {
            var stored = await db.Users.SingleAsync(u => u.Id == bob.Id, Ct);
            Assert.Null(stored.TotpRecoveryCodes);
            Assert.Equal(DirectoryIdentity.Provider, stored.AuthSource);
            var link = await db.ExternalLogins.SingleAsync(l => l.UserId == bob.Id, Ct);
            Assert.Equal((DirectoryIdentity.Issuer([DirectoryHost], false, "dc=example,dc=test"), "bob"), (link.Issuer, link.Subject));
            var actions = await db.AuditLog.Where(a => a.UserId == admin.Id).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct);
            Assert.Equal(["user.2fa.reset", "user.directory-link", "user.links-removed"], actions);
        });
    }

    [Fact]
    public async Task A_demoted_or_signed_out_admins_open_page_changes_nothing()
    {
        await SetUpDirectoryAndSsoAsync();
        var bob = await AddUserAsync("bob", GroupLevels.User);
        await GiveTwoFactorAndSsoAsync(bob);
        var demoted = await CallerAsync(await AddUserAsync("demoted", GroupLevels.Admin));
        var signedOut = await CallerAsync(await AddUserAsync("signed-out", GroupLevels.Admin));
        await _factory.UpdateAsync(async db =>
        {
            await db.Users.Where(u => u.Id == demoted.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct);
            await db.Sessions.Where(s => s.Id == signedOut.SessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct);
        });

        foreach (var action in Actions(bob.Id))
        {
            Assert.Equal(UserSignIns.AdminOnly, (await RunAsync(demoted, action))?.Message);
            Assert.Same(AdminError.NotAuthorized, await RunAsync(signedOut, action));
        }

        Assert.True(await SecretExistsAsync(PasswordSignIn.TotpSecretName(bob.Id)));
        Assert.Equal(["keycloak"], await ProvidersAsync(bob.Id));
    }

    [Fact]
    public async Task Admins_unlink_their_own_on_the_account_page_but_can_leave_someone_else_without_a_way_in()
    {
        await SetUpDirectoryAndSsoAsync();
        var root = await AddUserAsync("root", GroupLevels.Admin);
        var other = await AddUserAsync("other", GroupLevels.User);
        await GiveTwoFactorAndSsoAsync(root);
        await GiveTwoFactorAndSsoAsync(other);
        var caller = await CallerAsync(root);

        Assert.Equal(OidcAdminActions.ConfirmFirst, (await RunAsync(caller, RemoveSso(root.Id)))?.Message);
        Assert.Equal(["keycloak"], await ProvidersAsync(root.Id));

        UserSignIns.Removal? removal = null;
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, async (services, current) =>
        {
            (removal, var error) = await UserSignIns.RemoveLinksAsync(services, current, other.Id, null, SecretFiles.None, Ct);
            return error;
        }));
        Assert.Equal(new UserSignIns.Removal(1, CanStillSignIn: false), removal);
    }

    [Fact]
    public async Task Removing_every_sso_link_needs_no_discovery_to_see_the_password_left()
    {
        await SetUpDirectoryAndSsoAsync();
        var bob = await AddUserAsync("bob", GroupLevels.User);
        await GiveTwoFactorAndSsoAsync(bob);
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == bob.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, LocalPasswords.Hash(bob, "Bob-pass-word-1")), Ct));
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));

        // As the Users page runs it: no provider's discovery document has been read.
        UserSignIns.Removal? removal = null;
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, admin, TimeProvider.System, async (services, current) =>
        {
            (removal, var error) = await UserSignIns.RemoveLinksAsync(services, current, bob.Id, null, SecretFiles.None, Ct);
            return error;
        }));

        Assert.Equal(new UserSignIns.Removal(1, CanStillSignIn: true), removal);
    }

    [Fact]
    public async Task Linking_to_the_directory_leaves_a_name_another_account_holds_alone()
    {
        await SetUpDirectoryAndSsoAsync();
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));
        var carol = await AddUserAsync("carol", GroupLevels.User);
        var holder = await AddUserAsync("carol-elsewhere", GroupLevels.User);
        var issuer = DirectoryIdentity.Issuer([DirectoryHost], false, "dc=example,dc=test");
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = "carol", UserId = holder.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        var refused = await RunAsync(admin, (services, caller) => UserSignIns.LinkDirectoryAsync(services, caller, carol.Id, Ct));

        Assert.StartsWith("Another account", refused?.Message, StringComparison.Ordinal);
        Assert.Empty(await ProvidersAsync(carol.Id));
    }

    [Fact]
    public async Task An_admin_can_make_a_directory_account_local_and_explicitly_relink_it()
    {
        await SetUpDirectoryAndSsoAsync();
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));
        var user = await AddUserAsync("local-convert", GroupLevels.User);
        await GiveTwoFactorAndSsoAsync(user);
        await _factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
            row.PasswordHash = LocalPasswords.Hash(row, "Local-pass-1");
            row.DirectoryObjectId = Guid.NewGuid();
            await db.SaveChangesAsync(Ct);
        });
        Assert.Null(await RunAsync(admin, (services, caller) => UserSignIns.LinkDirectoryAsync(services, caller, user.Id, Ct)));

        Assert.Null(await RunAsync(admin, (services, caller) => UserSignIns.MakeLocalAsync(services, caller, user.Id, Ct)));
        var row = await _factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == user.Id, Ct));
        Assert.True(row.DirectorySignInDisabled);
        Assert.Null(row.DirectoryObjectId);
        Assert.Equal(UserRules.LocalSource, row.AuthSource);
        Assert.Equal(["keycloak"], await ProvidersAsync(user.Id));
        Assert.True(LocalPasswords.Verify(row, "Local-pass-1", out _));

        Assert.Null(await RunAsync(admin, (services, caller) => UserSignIns.LinkDirectoryAsync(services, caller, user.Id, Ct)));
        row = await _factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == user.Id, Ct));
        Assert.False(row.DirectorySignInDisabled);
        Assert.Equal(DirectoryIdentity.Provider, row.AuthSource);
        Assert.Contains(DirectoryIdentity.Provider, await ProvidersAsync(user.Id));
    }

    [Fact]
    public async Task Unlinking_the_directory_never_turns_on_password_sign_in()
    {
        await SetUpDirectoryAndSsoAsync();
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));
        var user = await AddUserAsync("unlinked", GroupLevels.User);
        Assert.Null(await RunAsync(admin, (services, caller) => UserSignIns.LinkDirectoryAsync(services, caller, user.Id, Ct)));
        await _factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
            row.DirectoryObjectId = Guid.NewGuid();
            await db.SaveChangesAsync(Ct);
        });

        Assert.Null(await RunAsync(admin, async (services, caller) =>
            (await UserSignIns.RemoveLinksAsync(services, caller, user.Id, DirectoryIdentity.Provider, SecretFiles.None, Ct)).Error));

        var after = await _factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == user.Id, Ct));
        Assert.False(after.DirectorySignInDisabled);
        Assert.Equal(DirectoryIdentity.Provider, after.AuthSource);
        Assert.Null(after.DirectoryObjectId);
        Assert.DoesNotContain(DirectoryIdentity.Provider, await ProvidersAsync(user.Id));
    }

    [Fact]
    public async Task Making_an_account_local_requires_an_admin_and_a_homeport_password()
    {
        await SetUpDirectoryAndSsoAsync();
        var user = await AddUserAsync("local-no-password", GroupLevels.User);
        var co = await CallerAsync(await AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await AddUserAsync("root", GroupLevels.Admin));

        Assert.Equal(UserSignIns.AdminOnly, (await RunAsync(co, (services, caller) => UserSignIns.MakeLocalAsync(services, caller, user.Id, Ct)))?.Message);
        Assert.Contains("Set a HomePort password", (await RunAsync(admin, (services, caller) => UserSignIns.MakeLocalAsync(services, caller, user.Id, Ct)))!.Message, StringComparison.Ordinal);
        Assert.False((await _factory.QueryAsync(db => db.Users.SingleAsync(u => u.Id == user.Id, Ct))).DirectorySignInDisabled);
    }

    private static IEnumerable<Func<IServiceProvider, CurrentUser, Task<AdminError?>>> Actions(int userId) =>
    [
        (services, caller) => UserSignIns.ResetTwoFactorAsync(services, caller, userId, Ct),
        (services, caller) => UserSignIns.LinkDirectoryAsync(services, caller, userId, Ct),
        RemoveSso(userId),
    ];

    private static Func<IServiceProvider, CurrentUser, Task<AdminError?>> RemoveSso(int userId) =>
        async (services, caller) => (await UserSignIns.RemoveLinksAsync(services, caller, userId, null, SecretFiles.None, Ct)).Error;

    private IServiceScopeFactory Scopes => _factory.Services.GetRequiredService<IServiceScopeFactory>();

    private Task<AdminError?> RunAsync(CurrentUser caller, Func<IServiceProvider, CurrentUser, Task<AdminError?>> action) =>
        AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, action);

    private async Task SetUpDirectoryAndSsoAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await settings.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = [DirectoryHost], BaseDn = "dc=example,dc=test" }, Ct);
        await settings.SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true }, Ct);
        await settings.SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { Enabled = true }, Ct);
    }

    /// <summary>Two-factor sign-in on and a single sign-on link, and nothing else to sign in with.</summary>
    private async Task GiveTwoFactorAndSsoAsync(User user)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "FAKETOTPSECRET", Ct);
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpRecoveryCodes, "fake-code-hash"), Ct);
        db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://idp.example.test", Subject = user.Username, UserId = user.Id, Linked = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    private Task<User> AddUserAsync(string username, int groupId) => _factory.AddUserAsync(username, groupId);

    /// <summary>The user as an open admin page knows them, with a real session.</summary>
    private async Task<CurrentUser> CallerAsync(User user)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        await _factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private async Task<bool> SecretExistsAsync(string name)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().ExistsAsync(name, Ct);
    }

    private async Task<List<string>> ProvidersAsync(int userId)
    {
        List<string> providers = [];
        await _factory.UpdateAsync(async db => providers = await db.ExternalLogins.Where(l => l.UserId == userId).Select(l => l.Provider).ToListAsync(Ct));
        return providers;
    }
}
