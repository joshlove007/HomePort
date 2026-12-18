using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Only Admins change which providers HomePort trusts and who gets which group; Co-Admins look.</summary>
public sealed class OidcAdminActionsTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Co_admins_change_only_the_auto_redirect_of_the_global_settings()
    {
        await _test.ConfigureAsync();
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        Assert.Equal(OidcAdminActions.GlobalAdminOnly, await SaveGlobalAsync(coAdmin, s => s.DefaultGroupId = GroupLevels.PowerUser));
        Assert.Equal(OidcAdminActions.GlobalAdminOnly, await SaveGlobalAsync(coAdmin, s => s.AutoCreateUsers = false));
        Assert.Equal(OidcAdminActions.AdminGroupsAdminOnly, await SaveGlobalAsync(coAdmin, s => s.GroupMappings = new() { ["Everyone"] = GroupLevels.CoAdmin }));
        Assert.Null(await SaveGlobalAsync(coAdmin, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, "keycloak")));

        var saved = await GlobalAsync();
        Assert.True(saved.AutoRedirect);
        Assert.Equal(GroupLevels.User, saved.DefaultGroupId);
        Assert.True(saved.AutoCreateUsers);
        Assert.Empty(saved.GroupMappings ?? []);

        Assert.Null(await SaveGlobalAsync(admin, s => s.GroupMappings = new() { ["Owners"] = GroupLevels.Admin }));
        Assert.Equal(GroupLevels.Admin, (await GlobalAsync()).GroupMappings!["Owners"]);

        // The check reads the database at the time of the change: a demoted admin's open page can't save any more.
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == admin.Id!.Value).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));
        Assert.Equal(OidcAdminActions.GlobalAdminOnly, await SaveGlobalAsync(admin, s => s.Enabled = false));
    }

    [Fact]
    public async Task Only_admins_change_providers_certificates_and_other_peoples_links()
    {
        await _test.ConfigureAsync();
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var someone = await _test.AddUserAsync("someone", GroupLevels.User);
        var links = await _test.WithDbAsync(async db =>
        {
            var theirs = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "theirs", UserId = someone.Id, Linked = DateTime.UtcNow };
            var own = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "own", UserId = coAdmin.Id!.Value, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(theirs, own);
            await db.SaveChangesAsync(Ct);
            return (Theirs: theirs.Id, Own: own.Id);
        });

        await using var scope = _test.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var evil = new OidcProviderSettings { Enabled = true, ClientId = "evil", DiscoveryUrl = "https://evil.example/.well-known/openid-configuration" };

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.SaveProviderAsync(db, store, secrets, coAdmin, DateTime.UtcNow, "keycloak", evil, "evil-secret", Ct));
        Assert.Equal(FakeIdp.ClientId, (await store.GetAsync<OidcProviderSettings>("oidc.keycloak", Ct)).ClientId);
        Assert.Equal(FakeIdp.ClientSecret, await secrets.GetAsync("oidc.keycloak.clientSecret", Ct));

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.CreateEntraCertificateAsync(db, services.GetRequiredService<EntraCertificate>(), coAdmin, DateTime.UtcNow, Ct));
        Assert.Null(services.GetRequiredService<EntraCertificate>().Current);

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.RemoveLinkAsync(db, coAdmin, DateTime.UtcNow, links.Theirs, Ct));
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(db, coAdmin, DateTime.UtcNow, links.Own, Ct));

        Assert.Null(await OidcAdminActions.SaveProviderAsync(db, store, secrets, admin, DateTime.UtcNow, "keycloak", evil, "new-secret", Ct));
        Assert.Equal("evil", (await store.GetAsync<OidcProviderSettings>("oidc.keycloak", Ct)).ClientId);
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(db, admin, DateTime.UtcNow, links.Theirs, Ct));
        Assert.False(await db.ExternalLogins.AnyAsync(Ct));
    }

    [Fact]
    public async Task Co_admins_get_a_read_only_provider_page_without_subjects()
    {
        await _test.ConfigureAsync();
        var someone = await _test.AddUserAsync("someone", GroupLevels.User);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "subject-of-someone", UserId = someone.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        using var coAdmin = await _test.SignedInClientAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        using var admin = await _test.SignedInClientAsync(await _test.AddUserAsync("root", GroupLevels.Admin));

        var coAdminPage = await coAdmin.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);
        var adminPage = await admin.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);

        Assert.Contains("read-only view", coAdminPage, StringComparison.Ordinal);
        Assert.Contains("someone", coAdminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("subject-of-someone", coAdminPage, StringComparison.Ordinal);
        Assert.DoesNotContain(">Save<", coAdminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("read-only view", adminPage, StringComparison.Ordinal);
        Assert.Contains("subject-of-someone", adminPage, StringComparison.Ordinal);

        using var user = await _test.SignedInClientAsync(someone);
        using var refused = await user.GetAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task An_open_page_of_someone_demoted_locked_or_signed_out_saves_nothing()
    {
        await _test.ConfigureAsync();
        var demoted = await CallerAsync(await _test.AddUserAsync("demoted", GroupLevels.CoAdmin));
        var locked = await CallerAsync(await _test.AddUserAsync("locked", GroupLevels.CoAdmin));
        var signedOut = await CallerAsync(await _test.AddUserAsync("signed-out", GroupLevels.Admin));
        await _test.WithDbAsync(async db =>
        {
            await db.Users.Where(u => u.Id == demoted.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct);
            await db.Users.Where(u => u.Id == locked.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, true), Ct);
            return await db.Sessions.Where(s => s.Id == signedOut.SessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct);
        });

        // Even the auto-redirect, the one thing a Co-Admin may change.
        foreach (var caller in new[] { demoted, locked, signedOut })
        {
            Assert.Equal(OidcAdminActions.NotAllowed, await SaveGlobalAsync(caller, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, "keycloak")));
        }

        Assert.False((await GlobalAsync()).AutoRedirect);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.SaveProviderAsync(db, store, secrets, signedOut, DateTime.UtcNow, "keycloak", new OidcProviderSettings(), "x", Ct));
        Assert.Equal(FakeIdp.ClientId, (await store.GetAsync<OidcProviderSettings>("oidc.keycloak", Ct)).ClientId);
    }

    /// <summary>The user as an open admin page knows them, with a real session.</summary>
    private async Task<CurrentUser> CallerAsync(User user)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private async Task<string?> SaveGlobalAsync(CurrentUser caller, Action<OidcSettings> change)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var submitted = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
        change(submitted);
        return await OidcAdminActions.SaveGlobalAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), store, caller, DateTime.UtcNow, submitted, Ct);
    }

    private async Task<OidcSettings> GlobalAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Ct);
    }
}
