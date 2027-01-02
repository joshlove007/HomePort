using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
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

    /// <summary>The file may be back in a moment, and with it the only way in.</summary>
    [Fact]
    public async Task The_only_provider_an_admin_comes_through_stays_while_its_secret_file_cannot_be_read()
    {
        var admin = await OnlyByProviderAsync();
        await ChangeStoredAsync(p => p.ClientSecretFile = SecretStore.FileReferencePrefix + Path.Combine(_test.SecretFilesPath, "away"));

        Assert.Equal(SignInMethods.NoAdminLeft, await ChangeAsync(admin, "single sign-on off"));
        Assert.Equal(SignInMethods.NoAdminLeft, await ChangeAsync(admin, "provider off"));
        Assert.True((await SettingsAsync<OidcSettings>(OidcSettings.Section)).Enabled);
        Assert.True((await SettingsAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(Provider))).Enabled);

        // It blocks nothing else.
        Assert.Null(await SaveProviderAsync(admin, p => p.RecheckHours = 5));
        Assert.Null(await SaveGlobalAsync(admin, s => s.AutoCreateUsers = !s.AutoCreateUsers));
        Assert.Null(await SaveTextAsync(SigninSettings.LayoutSsoFirst, "Hello"));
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

    /// <summary>
    /// A repair starts from strict choices, often with sign-in switched off. Saved like that it leaves nobody, so it waits until an Admin
    /// has switched it on, or has the Local account.
    /// </summary>
    [Theory]
    [InlineData("the provider", "groupMappings")]
    [InlineData("the provider", "twoFactor")]
    [InlineData("single sign-on", "groupMappings")]
    [InlineData("single sign-on", "defaultGroupId")]
    public async Task A_repair_leaves_an_Admin_who_can_sign_in(string what, string field)
    {
        var admin = await OnlyByProviderAsync();
        var section = what == "the provider" ? OidcProviderSettings.SectionFor(Provider) : OidcSettings.Section;
        var whole = await JsonAsync(section);
        await DamageAsync(section, field);

        Assert.Equal(SignInMethods.RepairNeedsAnAdmin.Message, await RepairAsync(on: false));
        Assert.True(await IsDamagedAsync(section));
        Assert.Null(await RepairAsync(on: true));
        Assert.False(await IsDamagedAsync(section));

        await StoreAsync(section, whole);
        await DamageAsync(section, field);
        await AddLocalAccountAsync();
        Assert.Null(await RepairAsync(on: false));
        Assert.False(await IsDamagedAsync(section));

        Task<string?> RepairAsync(bool on) => what == "the provider" ? RepairProviderAsync(admin, on) : RepairGlobalAsync(admin, on);
    }

    /// <summary>Single sign-on and its provider are two pages, so one is saved first. In either order the second save closes it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repair_on_two_pages_gets_there_in_either_order(bool providerFirst)
    {
        var admin = await OnlyByProviderAsync();
        var sections = new[] { OidcProviderSettings.SectionFor(Provider), OidcSettings.Section };
        await DamageAsync(sections[0], "twoFactor");
        await DamageAsync(sections[1], "groupMappings");

        foreach (var provider in new[] { providerFirst, !providerFirst })
        {
            Assert.Equal(SignInMethods.RepairNeedsAnAdmin.Message, await RepairAsync(provider, on: false));
            Assert.Null(await RepairAsync(provider, on: true));
        }

        Assert.False(await IsDamagedAsync(sections[0]) || await IsDamagedAsync(sections[1]));
        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.True(await SignInMethods.AnyAdminCanAsync(scope.ServiceProvider, SecretFiles.UnknownCount, Ct));

        Task<string?> RepairAsync(bool provider, bool on) => provider ? RepairProviderAsync(admin, on) : RepairGlobalAsync(admin, on);
    }

    /// <summary>A provider no Admin has a link with is no reason to wait for its page.</summary>
    [Fact]
    public async Task A_repair_doesnt_count_on_a_provider_no_Admin_comes_through()
    {
        var admin = await OnlyByProviderAsync();
        await DamageAsync(OidcProviderSettings.SectionFor(Provider), "twoFactor");
        await StoreAsync(OidcProviderSettings.SectionFor("google"), "{");
        await DamageAsync(OidcSettings.Section, "groupMappings");
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteDeleteAsync(Ct));

        Assert.Equal(SignInMethods.RepairNeedsAnAdmin.Message, await RepairGlobalAsync(admin, on: true));
        await AddLocalAccountAsync();
        Assert.Null(await RepairGlobalAsync(admin, on: true));
    }

    [Theory]
    [InlineData(LdapSettings.Both)]
    [InlineData(LdapSettings.External)]
    public async Task A_repaired_directory_leaves_an_Admin_who_can_sign_in(string mode)
    {
        var admin = await DirectoryAdminAsync();
        var ldap = Directory(mode);
        await SaveAsync(LdapSettings.Section, ldap);
        await DamageAsync(LdapSettings.Section, "useStartTls");

        Assert.Equal(SignInMethods.NoAdminLeftCode, (await RepairDirectoryAsync(l => l.Enabled = false))?.Code);
        Assert.True(await IsDamagedAsync(LdapSettings.Section));
        // The address is another one for HomePort now, and the links go along.
        Assert.Null(await RepairDirectoryAsync(l => (l.UseSsl, l.Hosts) = (true, ["dc.example.test"])));
        Assert.False(await IsDamagedAsync(LdapSettings.Section));

        async Task<AdminError?> RepairDirectoryAsync(Action<LdapSettings> change)
        {
            var left = FormSnapshot.Copy(await ToRepairAsync<LdapSettings>(LdapSettings.Section));
            change(left);
            await using var scope = _test.Scopes.CreateAsyncScope();
            return await AdminPage.RunAsCallerAsync(_test.Scopes, admin, TimeProvider.System, async (services, current) =>
            {
                Confirmed.WithPassword(services, admin.SessionId!, await _test.StampAsync(admin.Id!.Value));
                return await SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), await services.GetRequiredService<SettingsStore>().GetToRepairAsync<SigninSettings>(SigninSettings.Section, Ct),
                    left, SecretStore.Masked, null, "again", _ => { }, Ct);
            });
        }
    }

    private async Task<string?> RepairGlobalAsync(CurrentUser admin, bool on)
    {
        var form = FormSnapshot.Copy(await ToRepairAsync<OidcSettings>(OidcSettings.Section));
        // Nobody can tell which group people got, so the page shows it off.
        Assert.False(form.Enabled);
        form.Enabled = on;
        return await OidcAdminActions.SaveGlobalAsync(_test.Scopes, admin, form, Confirmed.Passed, Ct);
    }

    private async Task<string?> RepairProviderAsync(CurrentUser admin, bool on)
    {
        var form = FormSnapshot.Copy(await ToRepairAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(Provider)));
        Assert.False(form.Enabled);
        // The strict choice is a second step for everybody, which this Admin doesn't have.
        (form.Enabled, form.TwoFactor) = (on, OidcProviderSettings.TwoFactorNone);
        return await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, Provider, form, SecretStore.Masked, Confirmed.Passed, Ct);
    }

    private async Task AddLocalAccountAsync()
    {
        var local = await _test.AddUserAsync("emergency", GroupLevels.Admin, change: u => (u.PasswordHash, u.IsLocalAccount, u.DirectorySignInDisabled) = ("x", true, true));
        await SetSecretAsync(PasswordSignIn.TotpSecretName(local.Id), Code);
    }

    private Task<string> JsonAsync(string section) => _test.WithDbAsync(db => db.Settings.Where(s => s.Name == section).Select(s => s.Json).SingleAsync(Ct));

    private Task<int> StoreAsync(string section, string json) => _test.WithDbAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow.AddDays(-1) });
        return await db.SaveChangesAsync(Ct);
    });

    private async Task DamageAsync(string section, string field)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(await JsonAsync(section))!;
        json[field] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonArray());
        await StoreAsync(section, json.ToJsonString());
        Assert.True(await IsDamagedAsync(section));
    }

    private async Task<bool> IsDamagedAsync(string section) => !HomePort.Web.Backups.SettingsCheck.CanBeRead(section, await JsonAsync(section));

    private async Task<T> ToRepairAsync<T>(string section)
        where T : ReadableWhenDamaged, new()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetToRepairAsync<T>(section, Ct);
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

    [Theory]
    [InlineData("redirect", "the sign-in page goes straight to Keycloak")]
    [InlineData("SHIP", "HomePort takes its people from SHIP")]
    [InlineData("only single sign-on", "the sign-in page only offers single sign-on")]
    public async Task The_provider_people_are_sent_to_keeps_what_it_proves_itself_with(string sent, string why)
    {
        var admin = await WithAnotherWayInAsync();
        await SendToProviderAsync(sent);

        // Whether an Admin said it needs a secret or nobody did, it had one and sign-in used it.
        foreach (var auth in new[] { OidcProviderSettings.AuthSecret, OidcProviderSettings.AuthNotChosen })
        {
            await ChangeStoredAsync(p => p.ClientAuth = auth);
            Assert.StartsWith("Not saved: " + why, await SaveProviderAsync(admin, _ => { }, string.Empty), StringComparison.Ordinal);
            Assert.Equal("synthetic-secret", await SecretAsync(OidcProviderSettings.SecretName(Provider)));
        }

        Assert.StartsWith("Not saved: " + why, await ChangeAsync(admin, "a secret file that isn't there"), StringComparison.Ordinal);

        // Another name or a new secret is nobody's problem, and a public client needs none.
        Assert.Null(await SaveProviderAsync(admin, p => p.RecheckHours = 5));
        Assert.Null(await SaveProviderAsync(admin, p => p.ClientAuth = OidcProviderSettings.AuthSecret, "synthetic-other"));
        Assert.Null(await SaveProviderAsync(admin, p => p.ClientAuth = OidcProviderSettings.AuthNone, string.Empty));
        Assert.Null(await SecretAsync(OidcProviderSettings.SecretName(Provider)));
        Assert.Null(await SaveProviderAsync(admin, p => p.RecheckHours = 6));
    }

    [Fact]
    public async Task A_provider_nobody_is_sent_to_may_lose_its_secret()
    {
        var admin = await WithAnotherWayInAsync();
        Assert.Null(await SaveProviderAsync(admin, _ => { }, string.Empty));

        // It doesn't work now, and nobody needs it to for another change.
        await SendToProviderAsync("redirect");
        Assert.Null(await SaveProviderAsync(admin, p => p.RecheckHours = 5));
    }

    [Fact]
    public async Task The_sign_in_page_isnt_sent_to_a_provider_that_doesnt_work()
    {
        var admin = await WithAnotherWayInAsync();

        Assert.Contains("goes straight to Google", await SaveGlobalAsync(admin, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, "google")), StringComparison.Ordinal);
        Assert.Null(await SaveGlobalAsync(admin, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, Provider)));
        Assert.Contains("goes straight to Keycloak", await ChangeAsync(admin, "provider off"), StringComparison.Ordinal);

        // All of single sign-on off shows the form, and without the redirect the provider is free again.
        Assert.Null(await ChangeAsync(admin, "single sign-on off"));
        Assert.Null(await SaveGlobalAsync(admin, s => (s.Enabled, s.AutoRedirect) = (true, false)));
        Assert.Null(await ChangeAsync(admin, "no client secret"));
    }

    [Fact]
    public async Task Only_single_sign_on_needs_one_provider_that_works()
    {
        var admin = await WithAnotherWayInAsync();
        await SendToProviderAsync("only single sign-on");

        // Another one does for it, and with none left the page shows its form.
        await SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings
        {
            Enabled = true, ClientId = "homeport", DiscoveryUrl = FakeIdp.DiscoveryUrl, ClientAuth = OidcProviderSettings.AuthNone,
        });
        Assert.Null(await SaveProviderAsync(admin, _ => { }, string.Empty));
        await SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings());
        Assert.Null(await ChangeAsync(admin, "provider off"));
        Assert.Contains("only offers single sign-on", await SaveProviderAsync(admin, p => p.Enabled = true), StringComparison.Ordinal);

        // The layout itself, which a Co-Admin may choose too.
        await SaveAsync(SigninSettings.Section, new SigninSettings { Layout = SigninSettings.LayoutClassic });
        Assert.Null(await SaveProviderAsync(admin, p => p.Enabled = true));
        Assert.Equal("signin.only-sso-depends", (await SaveTextAsync(SigninSettings.LayoutSsoOnly))?.Code);
        Assert.Equal(SigninSettings.LayoutClassic, (await SettingsAsync<SigninSettings>(SigninSettings.Section)).Layout);
        Assert.Null(await SaveTextAsync(SigninSettings.LayoutSsoFirst));
        Assert.Equal(SigninSettings.LayoutSsoFirst, (await SettingsAsync<SigninSettings>(SigninSettings.Section)).Layout);
    }

    // As a Co-Admin saves the sign-in page.
    private async Task<AdminError?> SaveTextAsync(string layout, string title = "")
    {
        var coAdmin = await CallerAsync(await _test.AddUserAsync("helper-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin));
        await using var scope = _test.Scopes.CreateAsyncScope();
        var files = await SignInMethods.PrepareSaveAsync(scope.ServiceProvider, Ct);
        return await AdminPage.RunAsCallerAsync(_test.Scopes, coAdmin, TimeProvider.System, (services, _) =>
            SigninSettingsAdmin.SavePageTextAsync(services, new SigninSettings { Layout = layout, Title = title }, files, Ct));
    }

    [Theory]
    [InlineData("http://id.example.com/.well-known/openid-configuration")]
    [InlineData("nonsense")]
    public async Task Nobody_is_sent_to_an_address_sign_in_always_refuses(string address)
    {
        var admin = await WithAnotherWayInAsync();
        await ChangeStoredAsync(p => p.DiscoveryUrl = address);

        Assert.Equal("signin.only-sso-depends", (await SaveTextAsync(SigninSettings.LayoutSsoOnly))?.Code);
        Assert.Contains("goes straight to Keycloak", await SaveGlobalAsync(admin, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, Provider)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nobody_is_sent_to_a_provider_whose_secret_file_cannot_be_read()
    {
        var admin = await WithAnotherWayInAsync();
        var file = Path.Combine(_test.SecretFilesPath, "sent-there");
        await ChangeStoredAsync(p => p.ClientSecretFile = SecretStore.FileReferencePrefix + file);

        Assert.Equal("signin.only-sso-depends", (await SaveTextAsync(SigninSettings.LayoutSsoOnly))?.Code);
        Assert.Contains("goes straight to Keycloak", await SaveGlobalAsync(admin, s => (s.AutoRedirect, s.AutoRedirectProvider) = (true, Provider)), StringComparison.Ordinal);

        // Like that already, it's in nobody's way: not for the page's words, nor for the provider's own settings.
        await SendToProviderAsync("redirect");
        await SendToProviderAsync("only single sign-on");
        Assert.Null(await SaveTextAsync(SigninSettings.LayoutSsoOnly, "Hello"));
        Assert.Null(await SaveProviderAsync(admin, p => p.RecheckHours = 5));
        Assert.Null(await SaveProviderAsync(admin, p => p.ClientSecretFile = SecretStore.FileReferencePrefix + file + "-2"));

        // Once it's there, the page may send people to it, and it stays.
        await File.WriteAllTextAsync(file + "-2", "synthetic-file", Ct);
        await SaveAsync(SigninSettings.Section, new SigninSettings());
        Assert.Null(await SaveTextAsync(SigninSettings.LayoutSsoOnly));
        Assert.NotNull(await SaveProviderAsync(admin, p => p.ClientSecretFile = SecretStore.FileReferencePrefix + file));
    }

    [Fact]
    public async Task While_HomePort_follows_SHIP_a_redirect_to_another_provider_needs_nothing()
    {
        var admin = await WithAnotherWayInAsync();
        await SendToProviderAsync("redirect");
        await SaveAsync(OidcProviderSettings.SectionFor(OidcPresets.Ship), new OidcProviderSettings
        {
            Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://ship.example.test/.well-known/openid-configuration", ClientAuth = OidcProviderSettings.AuthNone,
        });
        Assert.Contains("goes straight to", await ChangeAsync(admin, "provider off"), StringComparison.Ordinal);

        await SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = "https://ship.example.test" });

        Assert.Null(await ChangeAsync(admin, "no client secret"));
        Assert.Null(await ChangeAsync(admin, "provider off"));
    }

    /// <summary>One is left that nobody said anything about: the message doesn't claim to know, and says what to do for that one.</summary>
    [Fact]
    public async Task With_only_single_sign_on_a_provider_HomePort_cannot_tell_about_is_named()
    {
        var admin = await WithAnotherWayInAsync();
        await SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings { Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" });
        await SaveAsync(SigninSettings.Section, new SigninSettings { Layout = SigninSettings.LayoutSsoOnly });

        var refused = await SaveProviderAsync(admin, p => p.Enabled = false);

        Assert.Contains("HomePort can't tell whether anybody could sign in with Other OpenID Connect", refused, StringComparison.Ordinal);
        Assert.EndsWith("If Other OpenID Connect needs no client secret, choose the public client for it on its page.", refused, StringComparison.Ordinal);

        // As it says.
        await SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings { Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration", ClientAuth = OidcProviderSettings.AuthNone });
        Assert.Null(await SaveProviderAsync(admin, p => p.Enabled = false));
    }

    /// <summary>An Admin with a password and one who is the Local account: an Admin can sign in whatever happens to the provider.</summary>
    private async Task<CurrentUser> WithAnotherWayInAsync()
    {
        await _test.ConfigureAsync(Provider);
        await SetSecretAsync(OidcProviderSettings.SecretName(Provider), "synthetic-secret");
        var local = await _test.AddUserAsync("emergency", GroupLevels.Admin, change: u => (u.PasswordHash, u.IsLocalAccount, u.DirectorySignInDisabled) = ("x", true, true));
        await SetSecretAsync(PasswordSignIn.TotpSecretName(local.Id), Code);
        return await CallerAsync(await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "x"));
    }

    private async Task SendToProviderAsync(string sent)
    {
        switch (sent)
        {
            case "redirect":
                var global = await SettingsAsync<OidcSettings>(OidcSettings.Section);
                (global.AutoRedirect, global.AutoRedirectProvider) = (true, Provider);
                await SaveAsync(OidcSettings.Section, global);
                break;
            case "SHIP":
                await ChangeStoredAsync(p => p.DiscoveryUrl = "https://ship.example.test/.well-known/openid-configuration");
                await SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = "https://ship.example.test" });
                break;
            default:
                await SaveAsync(SigninSettings.Section, new SigninSettings { Layout = SigninSettings.LayoutSsoOnly });
                break;
        }
    }

    private async Task ChangeStoredAsync(Action<OidcProviderSettings> change)
    {
        var provider = await SettingsAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(Provider));
        change(provider);
        await SaveAsync(OidcProviderSettings.SectionFor(Provider), provider);
    }

    /// <summary>
    /// Mappings that can't be read say nothing about who's an Admin, so the directory signs in the last one only when nothing else
    /// does. Whatever it decides, it takes nothing from them.
    /// </summary>
    [Theory]
    [InlineData("nothing else", true)]
    [InlineData("single sign-on", false)]
    [InlineData("single sign-on that's off", true)]
    [InlineData("a Local account", false)]
    public async Task Unreadable_directory_groups_let_the_last_Admin_in_only_when_its_the_only_way(string other, bool signsIn)
    {
        var admin = await DirectoryAdminAsync();
        var ldap = Directory(LdapSettings.Both);
        ldap.Groups = new() { Enabled = true, DenyWhenNoMatch = true, Unreadable = true };
        await SaveAsync(LdapSettings.Section, ldap);
        _test.Ldap.Accounts["alice"] = "Dir-pass-1";
        _test.Ldap.People["alice"] = new("alice@example.com", "Alice", null, Groups: new LdapGroups([]));
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, "copy"), Ct));
        if (other.StartsWith("single sign-on", StringComparison.Ordinal))
        {
            await _test.ConfigureAsync(Provider, provider: p => (p.Enabled, p.TwoFactor) = (other == "single sign-on", OidcProviderSettings.TwoFactorNone));
            await _test.WithDbAsync(async db =>
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = Provider, Issuer = FakeIdp.Issuer, Subject = "alice", UserId = admin.Id!.Value, Linked = DateTime.UtcNow });
                return await db.SaveChangesAsync(Ct);
            });
        }
        else if (other == "a Local account")
        {
            await AddLocalAccountAsync();
        }

        var sessions = await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == admin.Id && !s.Revoked, Ct));
        using var client = _test.Client();
        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "", "signin", ("Username", "alice"), ("Password", "Dir-pass-1"));

        Assert.Equal(signsIn, SigninFixture.FindCookie(response, AuthSetup.CookieName) is not null);
        Assert.Equal(signsIn ? 1 : 0, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "ldap.lastAdminKept", Ct)));
        Assert.True(await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == admin.Id && !s.Revoked, Ct)) >= sessions);
        var after = await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == admin.Id, Ct));
        Assert.Equal((GroupLevels.Admin, "copy"), (after.GroupId, signsIn ? "copy" : after.PasswordHash));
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
