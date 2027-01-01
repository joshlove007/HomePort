using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Saving how people sign in is refused when it leaves no Admin a way in, while one had one before.</summary>
public sealed class LastWayInTests : IDisposable
{
    private const string Provider = "keycloak";
    private const string Code = "JBSWY3DPEHPK3PXP";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_secret_file_that_hangs_keeps_one_read_busy_however_many_ask()
    {
        var file = "file:/run/secrets/" + Guid.NewGuid().ToString("N");
        var (reads, answer) = (0, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        Task<bool> AskAsync(TimeSpan limit) => SignInMethods.ReadOnceAsync(file, () =>
        {
            Interlocked.Increment(ref reads);
            return answer.Task;
        }, limit, Ct);

        // Together, and again once its time is up: then without waiting.
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => AskAsync(TimeSpan.FromMilliseconds(50)))), Assert.False);
        Assert.False(await AskAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Equal(1, reads);

        // One that gives up takes the read from nobody else, and who waits gets its answer.
        using var gaveUp = new CancellationTokenSource();
        var left = SignInMethods.ReadOnceAsync(file, () => answer.Task, TimeSpan.FromMinutes(5), gaveUp.Token);
        var waiting = AskAsync(TimeSpan.FromMinutes(5));
        await gaveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        answer.SetResult(true);
        Assert.True(await waiting);

        // It's looked at again after that.
        while (Volatile.Read(ref reads) == 1)
        {
            Assert.True(await AskAsync(TimeSpan.FromMinutes(5)));
        }
    }

    public void Dispose() => _test.Dispose();

    // The provider was never asked in most of these, so nothing here depends on it answering.

    [Theory]
    [InlineData("single sign-on off")]
    [InlineData("provider off")]
    [InlineData("no client id")]
    [InlineData("no client secret")]
    [InlineData("a secret file that isn't there")]
    [InlineData("an untrusted second step nobody can give")]
    public async Task The_only_provider_an_admin_comes_through_stays(string change)
    {
        var admin = await OnlyByProviderAsync();

        Assert.Equal(SignInMethods.NoAdminLeft, await ChangeAsync(admin, change));
        Assert.True((await SettingsAsync<OidcSettings>(OidcSettings.Section)).Enabled);
        var kept = await SettingsAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(Provider));
        Assert.True(kept.Enabled && kept.ClientId.Length > 0 && kept.ClientSecretFile.Length == 0 && kept.TwoFactor == OidcProviderSettings.TwoFactorNone);
        Assert.Equal("synthetic-secret", await SecretAsync(OidcProviderSettings.SecretName(Provider)));

        // With a password somewhere it's theirs to choose.
        await _test.AddUserAsync("second", GroupLevels.Admin, change: u => u.PasswordHash = "x");
        Assert.Null(await ChangeAsync(admin, change));
    }

    [Theory]
    [InlineData("another password", true)]
    [InlineData("locked", false)]
    [InlineData("disabled", false)]
    [InlineData("a Co-Admin", false)]
    [InlineData("a code nobody can give", false)]
    [InlineData("Local account", true)]
    [InlineData("Local account without a code", false)]
    public async Task What_counts_as_another_way_in(string other, bool counts)
    {
        var admin = await OnlyByProviderAsync();
        var local = other.StartsWith("Local account", StringComparison.Ordinal);
        var second = await _test.AddUserAsync("second", other == "a Co-Admin" ? GroupLevels.CoAdmin : GroupLevels.Admin, change: u =>
        {
            u.PasswordHash = "x";
            (u.Locked, u.Disabled) = (other == "locked", other == "disabled");
            (u.IsLocalAccount, u.DirectorySignInDisabled) = (local, local);
        });
        if (other is "Local account" or "a code nobody can give")
        {
            await SetSecretAsync(PasswordSignIn.TotpSecretName(second.Id), local ? Code : "not base32: 0189!");
        }

        Assert.Equal(counts, await ChangeAsync(admin, "single sign-on off") is null);
    }

    [Fact]
    public async Task A_provider_that_doesnt_answer_never_blocks_a_repair()
    {
        var admin = await OnlyByProviderAsync();

        Assert.Null(await SaveProviderAsync(admin, p => p.DiscoveryUrl = "https://moved.example.test/.well-known/openid-configuration", "synthetic-moved"));
        // Moving it switched off trusting its second step, so a person turns that on again.
        Assert.Null(await SaveProviderAsync(admin, p => (p.TwoFactor, p.TrustProviderTwoFactor) = (OidcProviderSettings.TwoFactorAdmins, true)));
    }

    [Fact]
    public async Task A_provider_whose_second_step_is_the_only_way_in_doesnt_move()
    {
        var admin = await OnlyByProviderAsync();
        Assert.Null(await SaveProviderAsync(admin, p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins));

        Assert.Equal(SignInMethods.NoAdminLeft, await SaveProviderAsync(admin, p => p.DiscoveryUrl = "https://moved.example.test/.well-known/openid-configuration", "synthetic-moved", _ => Assert.Fail("Nothing was saved.")));

        // A code of HomePort's own does for that second step.
        await SetSecretAsync(PasswordSignIn.TotpSecretName(admin.Id!.Value), Code);
        Assert.Null(await SaveProviderAsync(admin, p => p.DiscoveryUrl = "https://moved.example.test/.well-known/openid-configuration", "synthetic-moved"));
    }

    [Fact]
    public async Task Whoever_had_no_way_in_before_may_still_save()
    {
        // Only a session is left: nobody could sign in again anyway.
        await _test.ConfigureAsync(Provider);
        Assert.Null(await ChangeAsync(await CallerAsync(await _test.AddUserAsync("alice", GroupLevels.Admin)), "single sign-on off"));
    }

    [Theory]
    [InlineData("directory off", true)]
    [InlineData("no servers", true)]
    [InlineData("HomePort passwords only", true)]
    [InlineData("another server", false)]
    public async Task The_directory_an_admin_comes_from_stays(string change, bool refused)
    {
        var admin = await DirectoryAdminAsync();

        var error = await SavePageAsync(admin, ldap =>
        {
            _ = change switch
            {
                "directory off" => ldap.Enabled = false,
                "no servers" => (ldap.Hosts = []).Count == 0,
                "HomePort passwords only" => (ldap.Mode = LdapSettings.Internal).Length > 0,
                _ => (ldap.Hosts = ["ldaps://dc2.example.test"]).Count > 0,
            };
        });

        Assert.Equal(refused ? "signin.no-admin-left" : null, error?.Code);
        Assert.Equal(!refused, (await SettingsAsync<LdapSettings>(LdapSettings.Section)).Hosts is ["ldaps://dc2.example.test"]);
    }

    [Fact]
    public async Task Only_the_directory_leaves_the_local_account_but_no_other_password()
    {
        await SaveAsync(LdapSettings.Section, Directory(LdapSettings.Both));
        var admin = await CallerAsync(await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "x"));

        Assert.Equal("signin.no-admin-left", (await SavePageAsync(admin, ldap => ldap.Mode = LdapSettings.External))?.Code);

        var local = await _test.AddUserAsync("emergency", GroupLevels.Admin, change: u => (u.PasswordHash, u.IsLocalAccount, u.DirectorySignInDisabled) = ("x", true, true));
        await SetSecretAsync(PasswordSignIn.TotpSecretName(local.Id), Code);
        Assert.Null(await SavePageAsync(admin, ldap => ldap.Mode = LdapSettings.External));
    }

    private async Task<CurrentUser> OnlyByProviderAsync()
    {
        await _test.ConfigureAsync(Provider);
        await SetSecretAsync(OidcProviderSettings.SecretName(Provider), "synthetic-secret");
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = Provider, Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        return await CallerAsync(alice);
    }

    private async Task<CurrentUser> DirectoryAdminAsync()
    {
        var ldap = Directory(LdapSettings.Both);
        await SaveAsync(LdapSettings.Section, ldap);
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.AuthSource = DirectoryIdentity.Provider);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin
            {
                Provider = DirectoryIdentity.Provider, Issuer = PasswordSignIn.DirectoryIssuer(ldap), Subject = PasswordSignIn.DirectorySubject("alice"), UserId = alice.Id, Linked = DateTime.UtcNow,
            });
            return await db.SaveChangesAsync(Ct);
        });
        return await CallerAsync(alice);
    }

    private static LdapSettings Directory(string mode) => new() { Enabled = true, Mode = mode, Hosts = ["ldaps://dc.example.test"], BaseDn = "dc=example,dc=test" };

    private Task<string?> ChangeAsync(CurrentUser admin, string change) => change switch
    {
        "single sign-on off" => SaveGlobalAsync(admin, s => s.Enabled = false),
        "provider off" => SaveProviderAsync(admin, p => p.Enabled = false),
        "no client id" => SaveProviderAsync(admin, p => p.ClientId = string.Empty),
        "no client secret" => SaveProviderAsync(admin, _ => { }, string.Empty),
        "a secret file that isn't there" => SaveProviderAsync(admin, p => p.ClientSecretFile = SecretStore.FileReferencePrefix + Path.Combine(_test.SecretFilesPath, "not-there")),
        _ => SaveProviderAsync(admin, p => (p.TwoFactor, p.TrustProviderTwoFactor) = (OidcProviderSettings.TwoFactorAdmins, false)),
    };

    private async Task<string?> SaveGlobalAsync(CurrentUser caller, Action<OidcSettings> change)
    {
        var settings = await SettingsAsync<OidcSettings>(OidcSettings.Section);
        change(settings);
        return await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, settings, Confirmed.Passed, Ct);
    }

    private async Task<string?> SaveProviderAsync(CurrentUser caller, Action<OidcProviderSettings> change, string? secret = SecretStore.Masked, Action<IReadOnlyList<string>>? forgotten = null)
    {
        var settings = await SettingsAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(Provider));
        change(settings);
        return await OidcAdminActions.SaveProviderAsync(_test.Scopes, caller, Provider, settings, secret, Confirmed.Passed, Ct, forgotten);
    }

    private async Task<AdminError?> SavePageAsync(CurrentUser caller, Action<LdapSettings> change)
    {
        var (signin, ldap) = (await SettingsAsync<SigninSettings>(SigninSettings.Section), await SettingsAsync<LdapSettings>(LdapSettings.Section));
        change(ldap);
        await SetSecretAsync(PasswordSignIn.TotpSecretName(caller.Id!.Value), Code);
        var code = Totp.Code(Code, Totp.StepAt(DateTimeOffset.UtcNow));
        return await AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, (services, current) =>
            SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), signin, ldap, SecretStore.Masked, code, "again", _ => { }, Ct));
    }

    private Task<CurrentUser> CallerAsync(User user) => _test.WithDbAsync(async db =>
    {
        var now = DateTime.UtcNow;
        var session = new Session { Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(Ct);
        return new CurrentUser(user.Id, user.Username, user.GroupId, session.Id);
    });

    private async Task<T> SettingsAsync<T>(string section)
        where T : class, new()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<T>(section, Ct);
    }

    private async Task SaveAsync<T>(string section, T settings)
        where T : class
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, settings, Ct);
    }

    private async Task<string?> SecretAsync(string name)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Ct);
    }

    private async Task SetSecretAsync(string name, string value)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Ct);
    }
}
