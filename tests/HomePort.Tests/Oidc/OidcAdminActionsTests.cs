using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Settings;
using Microsoft.Data.Sqlite;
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
    public async Task Saving_too_many_valid_pins_explains_the_limit_separately_from_a_bad_thumbprint()
    {
        await _test.ConfigureAsync();
        var admin = await CallerAsync(await _test.AddUserAsync("pins-admin", GroupLevels.Admin));
        var settings = await _test.WithDbAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("keycloak"), Ct));
        settings.PinnedKeys = [.. Enumerable.Range(0, OidcKeyPins.MaxPins).Select(i =>
            System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.SHA256.HashData([(byte)i])))];
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", settings, "synthetic", new Confirmation(null), Ct));
        settings.PinnedKeys.Add(System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.SHA256.HashData([(byte)OidcKeyPins.MaxPins])));
        Assert.Equal(OidcAdminActions.TooManyPins, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", settings, "synthetic", new Confirmation(null), Ct));
        settings.PinnedKeys = ["bad"];
        Assert.Equal(OidcAdminActions.InvalidPin, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", settings, "synthetic", new Confirmation(null), Ct));
    }

    [Fact]
    public async Task Only_admins_change_providers_certificates_and_other_peoples_links()
    {
        await _test.ConfigureAsync();
        // The co-admin has a password too, so their own link isn't their last way in.
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin, change: u => u.PasswordHash = LocalPasswords.Hash(u, "Co-admin-pass-1")));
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

        var scopes = _test.Scopes;
        var evil = new OidcProviderSettings { Enabled = true, ClientId = "evil", DiscoveryUrl = "https://evil.example/.well-known/openid-configuration" };

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.SaveProviderAsync(scopes, coAdmin, "keycloak", evil, "evil-secret", new Confirmation(null), Ct));
        Assert.Equal((FakeIdp.ClientId, FakeIdp.ClientSecret), await ProviderAsync());

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.CreateEntraCertificateAsync(scopes, coAdmin, Ct));
        Assert.Null(_test.App.Services.GetRequiredService<EntraCertificate>().Current);

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.RemoveLinkAsync(scopes, coAdmin, links.Theirs, Ct));
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(scopes, coAdmin, links.Own, Ct, await _test.StampAsync(coAdmin.Id)));

        Assert.Null(await OidcAdminActions.SaveProviderAsync(scopes, admin, "keycloak", evil, "new-secret", new Confirmation(null), Ct));
        Assert.Equal(("evil", "new-secret"), await ProviderAsync());

        // Letting it link admins is recorded once, for the security alert.
        evil.LinkAdmins = true;
        Assert.Null(await OidcAdminActions.SaveProviderAsync(scopes, admin, "keycloak", evil, SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Null(await OidcAdminActions.SaveProviderAsync(scopes, admin, "keycloak", evil, SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Equal(1, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == OidcAdminActions.LinkAdminsAction, Ct)));
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(scopes, admin, links.Theirs, Ct));
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Another_admins_link_only_goes_once_the_caller_confirmed_its_them()
    {
        await _test.ConfigureAsync();
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var admin = await CallerAsync(root);
        var secret = Totp.NewSecret();
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(root.Id), secret, Ct);
        }

        SignInProof.UsedUp(_test.App.Services, admin);
        foreach (var group in new[] { GroupLevels.CoAdmin, GroupLevels.User })
        {
            var other = await _test.AddUserAsync($"other{group}", group);
            var link = await _test.WithDbAsync(async db =>
            {
                var added = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = $"sub{group}", UserId = other.Id, Linked = DateTime.UtcNow };
                db.ExternalLogins.Add(added);
                await db.SaveChangesAsync(Ct);
                return added.Id;
            });
            if (group == GroupLevels.CoAdmin)
            {
                Assert.NotNull(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, admin, link, Ct));
                Assert.NotNull(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, admin, link, Ct, code: "000000x"));
                Assert.True(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.Id == link, Ct)));
            }

            var code = group == GroupLevels.CoAdmin ? Totp.Code(secret, Totp.StepAt(_test.Time.GetUtcNow())) : null;
            Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, admin, link, Ct, code: code));
        }

        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Removing_your_own_last_way_to_sign_in_is_refused()
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        var caller = await CallerAsync(alice);
        var (keycloak, synology) = await _test.WithDbAsync(async db =>
        {
            var usable = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            // Synology isn't switched on, so this link doesn't get her in.
            var off = new ExternalLogin { Provider = "synology", Issuer = "https://nas.example.test", Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(usable, off);
            await db.SaveChangesAsync(Ct);
            return (usable.Id, off.Id);
        });

        Assert.Equal(OidcAdminActions.LastSignInMethod, await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id)));
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, synology, Ct, await _test.StampAsync(caller.Id)));
        Assert.Equal(OidcAdminActions.LastSignInMethod, await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id)));

        // A password is another way in; an Admin may also leave someone else without one, like disabling the account.
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == alice.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, LocalPasswords.Hash(alice, "Alice-pass-1")), Ct));
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id)));
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));

        var bob = await _test.AddUserAsync("bob", GroupLevels.User);
        var bobsLink = await _test.WithDbAsync(async db =>
        {
            var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "bob", UserId = bob.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.Add(link);
            await db.SaveChangesAsync(Ct);
            return link.Id;
        });
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin)), bobsLink, Ct));
    }

    [Theory]
    [InlineData("works", true)]
    [InlineData("stale issuer", false)]
    [InlineData("no client id", false)]
    [InlineData("no discovery url", false)]
    [InlineData("discovery not read yet", true)]
    [InlineData("discovery unreachable", false)]
    [InlineData("public client", true)]
    [InlineData("confidential, no secret", false)]
    [InlineData("not chosen, no secret", false)]
    [InlineData("not chosen, secret undecryptable", false)]
    [InlineData("not chosen, secret file missing", false)]
    [InlineData("secret undecryptable", false)]
    [InlineData("secret file missing", false)]
    [InlineData("secret from a file", true)]
    [InlineData("secret file unreadable", false)]
    public async Task Another_link_counts_only_while_sign_in_would_accept_it(string state, bool counts)
    {
        // A Docker-style secret file.
        var secretFile = Path.Combine(_test.SecretFilesPath, "authentik-client-secret");
        await File.WriteAllTextAsync(secretFile, FakeIdp.ClientSecret + "\n", Ct);
        await _test.ConfigureAsync("keycloak");
        await _test.ConfigureAsync("authentik", provider: p =>
        {
            p.ClientId = state == "no client id" ? string.Empty : p.ClientId;
            p.DiscoveryUrl = state switch
            {
                "no discovery url" => string.Empty,
                "discovery unreachable" => "https://idp.test/no-such-document",
                _ => p.DiscoveryUrl,
            };
            p.ClientSecretFile = state switch
            {
                "secret file missing" or "not chosen, secret file missing" => "file:" + secretFile + "-gone",
                "secret from a file" or "secret file unreadable" => "file:" + secretFile,
                _ => string.Empty,
            };
            // Only an explicit public client counts without a secret. One whose mode no Admin chose yet counts like a
            // confidential client: without a secret, only the provider knows whether it would let HomePort in.
            p.ClientAuth = state switch
            {
                "public client" => OidcProviderSettings.AuthNone,
                _ when state.StartsWith("not chosen", StringComparison.Ordinal) => OidcProviderSettings.AuthNotChosen,
                _ => OidcProviderSettings.AuthSecret,
            };
        });
        if (state is "public client" or "confidential, no secret" or "not chosen, no secret" or "secret file missing" or "not chosen, secret file missing" or "secret from a file" or "secret file unreadable")
        {
            // Only the file (or nothing at all, for a client that proves itself with PKCE alone).
            await _test.WithDbAsync(db => db.Secrets.Where(s => s.Name == "oidc.authentik.clientSecret").ExecuteDeleteAsync(Ct));
        }
        else if (state is "secret undecryptable" or "not chosen, secret undecryptable")
        {
            // As after the Data Protection keys were replaced.
            await _test.WithDbAsync(db => db.Secrets.Where(s => s.Name == "oidc.authentik.clientSecret").ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedValue, "not-protected-by-these-keys"), Ct));
        }

        if (state == "works")
        {
            // What a sign-in through the provider leaves behind. Otherwise removing a link reads the document first.
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OidcHttp>().GetDiscoveryAsync(FakeIdp.DiscoveryUrl, fresh: false, Ct);
        }

        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        var keycloak = await _test.WithDbAsync(async db =>
        {
            var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            // Linked while the provider had another issuer (it moved, or the settings point at another tenant now).
            var other = new ExternalLogin { Provider = "authentik", Issuer = state == "stale issuer" ? "https://old-idp.test" : FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(link, other);
            await db.SaveChangesAsync(Ct);
            return link.Id;
        });

        var caller = await CallerAsync(alice);
        // Held open exclusively, like a Docker secret only root may read: refused safely instead of failing.
        await using var locked = state == "secret file unreadable" ? new FileStream(secretFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;

        var refused = await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id));

        Assert.Equal(counts ? null : OidcAdminActions.LastSignInMethod, refused);
    }

    [Fact]
    public async Task A_secret_file_is_read_before_the_write_lock_and_counts_only_for_the_file_it_was_read_from()
    {
        var folder = _test.SecretFilesPath;
        string secretFile = Path.Combine(folder, "authentik-client-secret"), otherFile = Path.Combine(folder, "other-client-secret");
        await File.WriteAllTextAsync(secretFile, FakeIdp.ClientSecret, Ct);
        await File.WriteAllTextAsync(otherFile, FakeIdp.ClientSecret, Ct);
        await _test.ConfigureAsync("keycloak");
        await _test.ConfigureAsync("authentik", provider: p => p.ClientSecretFile = "file:" + secretFile);
        await _test.WithDbAsync(db => db.Secrets.Where(s => s.Name == "oidc.authentik.clientSecret").ExecuteDeleteAsync(Ct));
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        var keycloak = await _test.WithDbAsync(async db =>
        {
            var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(link, new ExternalLogin { Provider = "authentik", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
            return link.Id;
        });

        var files = await SignInMethods.PrepareAsync(_test.Scopes, Ct);
        async Task<bool> WithoutKeycloakAsync(SecretFiles read)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return await SignInMethods.HasAnyAsync(scope.ServiceProvider, alice, [keycloak], read, Ct);
        }

        // The check itself never opens the file (held exclusively now), so it can run while holding the write lock.
        await using (new FileStream(secretFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(await WithoutKeycloakAsync(files));
        }

        Assert.False(await WithoutKeycloakAsync(SecretFiles.None));

        // Pointed at another file after the read: that one wasn't read, so the link doesn't count.
        await _test.ConfigureAsync("authentik", provider: p => p.ClientSecretFile = "file:" + otherFile);
        Assert.False(await WithoutKeycloakAsync(files));
        Assert.True(await WithoutKeycloakAsync(await SignInMethods.PrepareAsync(_test.Scopes, Ct)));
    }

    [Theory]
    [InlineData("off", true)]
    [InlineData("readable", true)]
    [InlineData("unreadable", false)]
    [InlineData("unreadable, recovery codes left", true)]
    [InlineData("malformed", false)]
    [InlineData("malformed, recovery codes left", true)]
    public async Task A_password_counts_only_while_its_two_factor_step_can_be_done(string twoFactor, bool counts)
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, change: u =>
        {
            u.PasswordHash = LocalPasswords.Hash(u, "Alice-pass-1");
            u.TotpRecoveryCodes = twoFactor.Contains("recovery", StringComparison.Ordinal) ? Totp.HashRecoveryCodes(Totp.NewRecoveryCodes()) : null;
        });
        if (twoFactor != "off")
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(alice.Id),
                twoFactor.StartsWith("malformed", StringComparison.Ordinal) ? "not base32: 0189!" : "FAKETOTPSECRET", Ct);
        }

        if (twoFactor.StartsWith("unreadable", StringComparison.Ordinal))
        {
            // As after the Data Protection keys were replaced: sign-in can then only take a recovery code.
            await _test.WithDbAsync(db => db.Secrets.Where(s => s.Name == PasswordSignIn.TotpSecretName(alice.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedValue, "not-protected-by-these-keys"), Ct));
        }

        var link = await _test.WithDbAsync(async db =>
        {
            var keycloak = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.Add(keycloak);
            await db.SaveChangesAsync(Ct);
            return keycloak.Id;
        });

        var refused = await OidcAdminActions.RemoveLinkAsync(_test.Scopes, await CallerAsync(alice), link, Ct, await _test.StampAsync(alice.Id));

        Assert.Equal(counts ? null : OidcAdminActions.LastSignInMethod, refused);
    }

    [Theory]
    [InlineData("no rule", true)]
    [InlineData("trusted provider, never proved a step", false)]
    [InlineData("trusted provider, proved a step before", true)]
    [InlineData("trusted provider, homeport code", true)]
    [InlineData("untrusted provider", false)]
    [InlineData("untrusted provider, proved a step before", false)]
    [InlineData("untrusted provider, homeport code", true)]
    [InlineData("untrusted provider, no rule", true)]
    [InlineData("untrusted provider, no rule, broken homeport code", false)]
    [InlineData("trusted provider, proved a step only through an identity linked before", false)]
    [InlineData("trusted provider, admins rule", true)]
    [InlineData("trusted provider, admins rule, mapping may make them an admin", false)]
    [InlineData("trusted provider, admins rule, missing mapping falls back to co-admin", false)]
    public async Task A_single_sign_on_link_counts_only_while_its_two_factor_rule_can_be_met(string state, bool counts)
    {
        await _test.ConfigureAsync("keycloak");
        await _test.ConfigureAsync("authentik", provider: p =>
        {
            p.TwoFactor = state.Contains("no rule", StringComparison.Ordinal) ? OidcProviderSettings.TwoFactorNone
                : state.Contains("admins rule", StringComparison.Ordinal) ? OidcProviderSettings.TwoFactorAdmins
                : OidcProviderSettings.TwoFactorEveryone;
            p.TrustProviderTwoFactor = !state.StartsWith("untrusted", StringComparison.Ordinal);
            if (state.Contains("mapping", StringComparison.Ordinal))
            {
                // Sign-in applies the rule after mapping, so a User this mapping may make an Admin is held to the Admins rule.
                p.GroupMappings = new() { ["HomePort Admins"] = state.Contains("missing", StringComparison.Ordinal) ? 7 : GroupLevels.Admin };
                p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
            }
        });
        if (state.Contains("missing", StringComparison.Ordinal))
        {
            await SaveGlobalAsync(await CallerAsync(await _test.AddUserAsync("fallback-admin", GroupLevels.Admin)), s => s.DefaultGroupId = GroupLevels.CoAdmin);
        }
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        if (state.EndsWith("homeport code", StringComparison.Ordinal))
        {
            // A broken one (malformed, no recovery codes left) is asked for by an untrusted provider but can't be given.
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(alice.Id),
                state.Contains("broken", StringComparison.Ordinal) ? "not base32: 0189!" : "JBSWY3DPEHPK3PXP", Ct);
        }

        var keycloak = await _test.WithDbAsync(async db =>
        {
            var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(link, new ExternalLogin { Provider = "authentik", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow });
            if (state.Contains("proved a step", StringComparison.Ordinal) && !state.Contains("never", StringComparison.Ordinal))
            {
                // Made before this link: the proof belongs to whatever identity was linked then, not this one.
                var now = state.Contains("linked before", StringComparison.Ordinal) ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow;
                db.Sessions.Add(new Session
                {
                    Id = Guid.NewGuid().ToString("N"), UserId = alice.Id, Created = now, LastSeen = now, Expires = now.AddHours(1),
                    Method = OidcSessionInfo.MethodFor("authentik"), SecondFactor = OidcAssurance.ByProvider,
                });
            }

            await db.SaveChangesAsync(Ct);
            return link.Id;
        });

        var files = await SignInMethods.PrepareAsync(_test.Scopes, Ct);
        await using var check = _test.App.Services.CreateAsyncScope();

        Assert.Equal(counts, await SignInMethods.HasAnyAsync(check.ServiceProvider, alice, [keycloak], files, Ct));
    }

    [Fact]
    public async Task An_entra_certificate_link_counts_only_while_homeport_has_its_certificate()
    {
        await _test.ConfigureAsync("keycloak");
        await _test.ConfigureAsync("entra", provider: p => p.ClientAuth = OidcProviderSettings.AuthCertificate);
        var alice = await _test.AddUserAsync("alice", GroupLevels.User);
        var keycloak = await _test.WithDbAsync(async db =>
        {
            var link = new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow };
            db.ExternalLogins.AddRange(link, new ExternalLogin { Provider = "entra", Issuer = FakeIdp.Issuer, Subject = "o-alice", UserId = alice.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
            return link.Id;
        });
        var caller = await CallerAsync(alice);

        // Sign-in refuses Entra until the certificate exists.
        Assert.Equal(OidcAdminActions.LastSignInMethod, await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id)));

        _test.App.Services.GetRequiredService<EntraCertificate>().Create();
        Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, caller, keycloak, Ct, await _test.StampAsync(caller.Id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_link_isnt_made_again_automatically_by_name_or_email(bool ownLink)
    {
        await _test.ConfigureAsync();
        // Imported (trusted name and email) with a password, so the link isn't her last way in.
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test", u => u.PasswordHash = LocalPasswords.Hash(u, "Alice-pass-1"));
        using (var first = await _test.SignInAsync(_test.Client()))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(l => l.UserId == alice.Id, Ct));
        if (ownLink)
        {
            Assert.Null(await OidcAdminActions.RemoveLinkAsync(_test.Scopes, await CallerAsync(alice), link.Id, Ct, await _test.StampAsync(alice.Id)));
        }
        else
        {
            var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
            Assert.Null(await HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(_test.Scopes, admin, TimeProvider.System, async (services, current) =>
                (await HomePort.Web.Users.UserSignIns.RemoveLinksAsync(services, current, alice.Id, null, SecretFiles.None, Ct)).Error));
        }

        Assert.False((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == alice.Id, Ct))).IdentifiersTrusted);
        using (var again = await _test.SignInAsync(_test.Client()))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
        }

        Assert.Single(_test.SignIns);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == alice.Id, Ct)));
    }

    [Fact]
    public async Task A_re_import_doesnt_undo_a_removed_link()
    {
        using var organizr = new OrganizrFixture();
        await ImportAsync(organizr);
        await _test.ConfigureAsync();
        // Organizr's alice (id 2) matches the provider's alice by name and email, so her first sign-in links automatically.
        using (var first = await _test.SignInAsync(_test.Client()))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        Assert.True(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == 2 && l.Provider == "keycloak", Ct)));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        Assert.Null(await HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(_test.Scopes, admin, TimeProvider.System, async (services, current) =>
            (await HomePort.Web.Users.UserSignIns.RemoveLinksAsync(services, current, 2, null, SecretFiles.None, Ct)).Error));

        await ImportAsync(organizr);
        await _test.ConfigureAsync();
        using (var again = await _test.SignInAsync(_test.Client()))
        {
            Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
        }

        Assert.Single(_test.SignIns);
        Assert.False((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == 2, Ct))).IdentifiersTrusted);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == 2 && l.Provider == "keycloak", Ct)));
    }

    private async Task ImportAsync(OrganizrFixture organizr)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var importer = HomePort.Web.Import.ImportRunner.Create(scope.ServiceProvider);
        var dataPath = scope.ServiceProvider.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath;
        await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, dataPath, null, Ct);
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
        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.SaveProviderAsync(_test.Scopes, signedOut, "keycloak", new OidcProviderSettings(), "x", new Confirmation(null), Ct));
        Assert.Equal(FakeIdp.ClientId, (await ProviderAsync()).ClientId);
    }

    [Fact]
    public async Task A_co_admin_save_cannot_overwrite_an_admins_change_made_while_it_runs()
    {
        await _test.ConfigureAsync();
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        var submitted = await GlobalAsync();
        submitted.AutoRedirect = true;
        submitted.AutoRedirectProvider = "keycloak";
        SqliteException? adminWrite = null;

        // An Admin's save tries to land between the Co-Admin's read of the stored settings and their write: it has to
        // wait (here it gives up after a second) instead of being overwritten by the Co-Admin's stale copy.
        _test.Saves.Before = async _ =>
        {
            _test.Saves.Before = null;
            await using var other = new SqliteConnection($"Data Source={_test.DatabasePath};Default Timeout=1;Pooling=False");
            await other.OpenAsync(Ct);
            await using var update = other.CreateCommand();
            update.CommandText = "UPDATE Settings SET Json = '{\"enabled\":false}' WHERE Name = 'oidc'";
            adminWrite = await Assert.ThrowsAsync<SqliteException>(() => update.ExecuteNonQueryAsync(Ct));
        };

        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, coAdmin, submitted, new Confirmation(null), Ct));

        Assert.Equal(5, adminWrite!.SqliteErrorCode); // SQLITE_BUSY
        var saved = await GlobalAsync();
        Assert.True(saved.AutoRedirect);
        Assert.True(saved.Enabled);
    }

    [Fact]
    public async Task Only_a_full_admin_editing_someone_else_keeps_their_account_auto_linkable()
    {
        var byAdmin = await _test.AddUserAsync("by-admin", GroupLevels.User, "a@example.test");
        var byCoAdmin = await _test.AddUserAsync("by-co-admin", GroupLevels.User, "c@example.test");
        using (var admin = await _test.SignedInClientAsync(await _test.AddUserAsync("root", GroupLevels.Admin)))
        {
            (await CompatCalls.PutAsync(admin, $"/api/v2/users/{byAdmin.Id}", new { email = "a2@example.test" })).AssertSuccess("User info updated");
        }

        using (var coAdmin = await _test.SignedInClientAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin)))
        {
            (await CompatCalls.PutAsync(coAdmin, $"/api/v2/users/{byCoAdmin.Id}", new { email = "c2@example.test" })).AssertSuccess("User info updated");
        }

        Assert.True((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == byAdmin.Id, Ct))).IdentifiersTrusted);
        Assert.False((await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == byCoAdmin.Id, Ct))).IdentifiersTrusted);
        Assert.Equal("import", (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == byCoAdmin.Id, Ct))).AuthSource);
    }

    [Fact]
    public async Task A_provider_and_its_secret_change_together_or_not_at_all()
    {
        await _test.ConfigureAsync();
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var changed = new OidcProviderSettings { Enabled = true, ClientId = "new-client", DiscoveryUrl = FakeIdp.DiscoveryUrl };

        // Writing the secret fails after the settings were saved: neither may stay.
        _test.Saves.Before = data =>
            data.Context!.ChangeTracker.Entries<Secret>().Any() ? throw new InvalidOperationException("disk full") : Task.CompletedTask;
        await Assert.ThrowsAsync<InvalidOperationException>(() => OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", changed, "new-secret", new Confirmation(null), Ct));
        _test.Saves.Before = null;

        Assert.Equal((FakeIdp.ClientId, FakeIdp.ClientSecret), await ProviderAsync());
    }

    [Fact]
    public async Task A_stored_client_secret_follows_a_new_discovery_url_only_when_typed_again()
    {
        await _test.ConfigureAsync();
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        OidcProviderSettings At(string discoveryUrl) => new() { Enabled = true, ClientId = FakeIdp.ClientId, DiscoveryUrl = discoveryUrl };
        const string Elsewhere = "https://evil.example.test/.well-known/openid-configuration";

        Assert.Equal(OidcAdminActions.ReenterClientSecret, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", At(Elsewhere), SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Equal(FakeIdp.DiscoveryUrl, (await StoredProviderAsync()).DiscoveryUrl);
        Assert.Equal((FakeIdp.ClientId, FakeIdp.ClientSecret), await ProviderAsync());

        // The same provider keeps it; typed again (or cleared) it may go to the new one.
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", At(FakeIdp.DiscoveryUrl), SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", At(Elsewhere), "synthetic-new", new Confirmation(null), Ct));
        Assert.Equal((FakeIdp.ClientId, "synthetic-new"), await ProviderAsync());
    }

    [Theory]
    [InlineData("address")]
    [InlineData("client")]
    public async Task What_was_trusted_goes_off_with_another_address_or_client_and_the_page_hears_it(string moves)
    {
        await _test.ConfigureAsync(provider: p => (p.TrustProviderTwoFactor, p.LinkAdmins, p.TrustUsernames, p.TwoFactorAcr, p.PinnedKeys) =
            (true, true, true, "strong", ["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"]));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var form = await StoredProviderAsync();
        IReadOnlyList<string>? heard = null;

        // The same provider keeps it all.
        form.Name = "Work";
        Assert.Null(await SaveAsync());
        Assert.Empty(heard!);
        Assert.Equal((true, true, true, "strong"), Trust(await StoredProviderAsync()));

        _ = moves == "address" ? form.DiscoveryUrl = "https://elsewhere.example.test/.well-known/openid-configuration" : form.ClientId = "other";
        Assert.Equal(3, OidcAdminRights.WouldForget(OidcPresets.Find("keycloak")!, await StoredProviderAsync(), form).Count);
        Assert.Null(await SaveAsync());

        var saved = await StoredProviderAsync();
        Assert.Equal((false, false, false, string.Empty), Trust(saved));
        Assert.Single(saved.PinnedKeys);
        Assert.Equal(["trusting its two-factor", "linking Admin and Co-Admin accounts automatically", "the acr value that means multi-factor"], heard!);
        Assert.Contains("switched off with it: trusting its two-factor", await _test.WithDbAsync(db =>
            db.AuditLog.Where(a => a.Action == OidcAdminActions.ProviderAction).OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Ct)), StringComparison.Ordinal);
        // The form itself isn't touched: a save that's refused is tried again with it.
        Assert.Equal((true, true, true, "strong"), Trust(form));

        // Turned on again for the new one, it stays.
        Assert.Null(await SaveAsync());
        Assert.Empty(heard!);
        Assert.Equal((true, true, true, "strong"), Trust(await StoredProviderAsync()));

        Task<string?> SaveAsync() => OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", form, "synthetic-new", Confirmed.Passed, Ct, off => heard = off);
        static (bool, bool, bool, string) Trust(OidcProviderSettings p) => (p.TrustProviderTwoFactor, p.LinkAdmins, p.TrustUsernames, p.TwoFactorAcr);
    }

    [Fact]
    public async Task A_form_from_before_somebody_elses_move_doesnt_turn_it_on_again()
    {
        await _test.ConfigureAsync(provider: p => (p.TrustProviderTwoFactor, p.LinkAdmins, p.TwoFactorAcr) = (true, true, "strong"));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var preset = OidcPresets.Find("keycloak")!;
        var (loaded, first, second) = (await StoredProviderAsync(), await StoredProviderAsync(), await StoredProviderAsync());
        IReadOnlyList<string>? heard = null;
        first.ClientId = second.ClientId = "other";
        Assert.Null(await SaveAsync(first, loaded));
        Assert.Equal(3, heard!.Count);

        // The other form only still says on; the page and the save both say it goes off.
        Assert.Equal(3, OidcAdminRights.WouldForget(preset, await StoredProviderAsync(), second, loaded).Count);
        Assert.Null(await SaveAsync(second, loaded));
        Assert.Equal(3, heard!.Count);
        var saved = await StoredProviderAsync();
        Assert.Equal((false, false, string.Empty), (saved.TrustProviderTwoFactor, saved.LinkAdmins, saved.TwoFactorAcr));

        // What somebody turned on for the new one since stays, and so does what this form turns on after loading it.
        saved.LinkAdmins = true;
        Assert.Null(await SaveAsync(saved, await StoredProviderAsync()));
        Assert.Empty(heard!);
        Assert.Null(await SaveAsync(second, loaded));
        Assert.Equal(["trusting its two-factor", "the acr value that means multi-factor"], heard!);
        Assert.True((await StoredProviderAsync()).LinkAdmins);

        Task<string?> SaveAsync(OidcProviderSettings form, OidcProviderSettings from) =>
            OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", form, "synthetic-new", Confirmed.Passed, Ct, off => heard = off, from);
    }

    [Fact]
    public async Task A_save_notes_when_the_connection_changed_also_when_it_goes_back()
    {
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        await _test.ConfigureAsync();
        var first = (await StoredProviderAsync()).DiscoveryUrl;
        var times = new List<DateTime?>();
        foreach (var (address, name) in new[] { ("https://b.example.test/.well-known/openid-configuration", "B"), ("https://b.example.test/.well-known/openid-configuration", "Renamed"), (first, "A") })
        {
            _test.Time.Offset += TimeSpan.FromSeconds(1);
            var form = await StoredProviderAsync();
            // A page never decides it.
            (form.DiscoveryUrl, form.Name, form.ConnectionChanged) = (address, name, DateTime.UnixEpoch);
            Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", form, "synthetic-new", Confirmed.Passed, Ct));
            times.Add((await StoredProviderAsync()).ConnectionChanged);
        }

        Assert.Equal(times[0], times[1]);
        Assert.True(times[0] > DateTime.UnixEpoch && times[2] > times[0]);
    }

    [Fact]
    public void A_first_setup_and_what_the_same_save_turns_on_keep_their_trust()
    {
        var preset = OidcPresets.Find("keycloak")!;
        var stored = new OidcProviderSettings { DiscoveryUrl = "https://a.example.test/.well-known/openid-configuration", LinkAdmins = false };
        var next = new OidcProviderSettings { DiscoveryUrl = "https://b.example.test/.well-known/openid-configuration", ClientId = "home", LinkAdmins = true };
        Assert.Empty(OidcAdminRights.ForgetTrust(preset, stored, next, DateTime.UtcNow));
        Assert.True(next.TrustProviderTwoFactor);

        stored.ClientId = "home";
        Assert.Equal(["trusting its two-factor"], OidcAdminRights.ForgetTrust(preset, stored, next, DateTime.UtcNow));
        Assert.True(next.LinkAdmins);

        // User names have a switch only where the provider has no login name of its own.
        (stored.TrustUsernames, next.TrustUsernames) = (true, true);
        Assert.Equal(["linking people by their user name"], OidcAdminRights.ForgetTrust(OidcPresets.Find("generic")!, stored, next, DateTime.UtcNow));
        Assert.False(next.TrustUsernames);
    }

    [Theory]
    [InlineData("https://ID.Example.Test:443/realms/Home?a=B", true)]
    [InlineData(" https://id.example.test/realms/Home?a=B ", true)]
    [InlineData("https://id.example.test/realms/home?a=B", false)]
    [InlineData("https://id.example.test/realms/Home?a=b", false)]
    [InlineData("https://id.example.test:8443/realms/Home?a=B", false)]
    [InlineData("http://id.example.test/realms/Home?a=B", false)]
    [InlineData("https://id.example.test/realms/Home/?a=B", false)]
    public void Another_way_to_write_the_same_address_is_the_same_provider(string written, bool same)
    {
        var stored = new OidcProviderSettings { DiscoveryUrl = "https://id.example.test/realms/Home?a=B", ClientId = "home" };
        var next = new OidcProviderSettings { DiscoveryUrl = written, ClientId = "home" };

        Assert.Equal(same, OidcAdminRights.ForgetTrust(OidcPresets.Find("generic")!, stored, next, DateTime.UtcNow).Count == 0);
        Assert.Equal(same, next.TrustProviderTwoFactor);
    }

    [Theory]
    [InlineData("0A1B2C3D-0000-4000-8000-00000000ABCD", "", true)]
    [InlineData("0A1B2C3D-0000-4000-8000-00000000ABCD", "https://id.example.test/.well-known/openid-configuration", true)]
    [InlineData("0a1b2c3d-0000-4000-8000-00000000abce", "", false)]
    [InlineData("0a1b2c3d-0000-4000-8000-00000000abce", "https://id.example.test/.well-known/openid-configuration", false)]
    [InlineData("contoso.example", "", false)]
    public void A_microsoft_tenant_id_in_capitals_is_the_same_tenant(string written, string address, bool same)
    {
        var stored = new OidcProviderSettings { TenantId = "0a1b2c3d-0000-4000-8000-00000000abcd", DiscoveryUrl = address, ClientId = "home" };
        var next = new OidcProviderSettings { TenantId = written, DiscoveryUrl = address, ClientId = "home" };

        Assert.Equal(same, OidcAdminRights.ForgetTrust(OidcPresets.Find("entra")!, stored, next, DateTime.UtcNow).Count == 0);
        Assert.Equal(same, next.TrustProviderTwoFactor);
    }

    [Fact]
    public async Task A_first_setup_keeps_the_defaults_and_the_first_move_after_it_counts()
    {
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin, change: u => u.PasswordHash = "x"));
        await SaveAsync(p => p.DiscoveryUrl = FakeIdp.DiscoveryUrl);
        await SaveAsync(p => (p.Enabled, p.ClientId) = (true, FakeIdp.ClientId));
        Assert.True((await StoredProviderAsync()).TrustProviderTwoFactor);

        // Nobody signed in with it yet, and it never had its secret: that makes no difference.
        await SaveAsync(p => p.DiscoveryUrl = "https://elsewhere.example.test/.well-known/openid-configuration");
        Assert.False((await StoredProviderAsync()).TrustProviderTwoFactor);

        async Task SaveAsync(Action<OidcProviderSettings> change)
        {
            var form = await StoredProviderAsync();
            change(form);
            Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", form, string.Empty, Confirmed.Passed, Ct));
        }
    }

    [Fact]
    public void The_order_of_two_spellings_of_a_group_is_a_change()
    {
        static OidcSettings With(params (string, int)[] rows) => new() { GroupMappings = rows.ToDictionary(row => row.Item1, row => row.Item2) };
        var stored = With(("owners", GroupLevels.User), ("OWNERS", GroupLevels.Admin), ("staff", GroupLevels.User));

        Assert.True(OidcAdminActions.PrivilegeChanged(stored, With(("OWNERS", GroupLevels.Admin), ("owners", GroupLevels.User), ("staff", GroupLevels.User))));
        Assert.False(OidcAdminActions.PrivilegeChanged(stored, With(("staff", GroupLevels.User), ("owners", GroupLevels.User), ("OWNERS", GroupLevels.Admin))));
    }

    [Fact]
    public async Task A_page_refused_after_someone_else_moved_the_provider_sees_the_move()
    {
        await _test.ConfigureAsync();
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var other = await CallerAsync(await _test.AddUserAsync("other", GroupLevels.Admin));
        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_test.Scopes, "keycloak", Ct);
        var form = new OidcProviderSettings { Enabled = true, ClientId = FakeIdp.ClientId, DiscoveryUrl = loaded.DiscoveryUrl, ClientAuth = OidcProviderSettings.AuthNone };
        Assert.False(CredentialBindings.NeedsSecretsAgain("oidc.keycloak", loaded, form));

        // Another admin moves the provider and types its secret; this page then saves its unchanged address.
        var moved = new OidcProviderSettings { Enabled = true, ClientId = FakeIdp.ClientId, DiscoveryUrl = "https://elsewhere.example.test/.well-known/openid-configuration" };
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, other, "keycloak", moved, "synthetic-elsewhere", new Confirmation(null), Ct));
        Assert.Equal(OidcAdminActions.ReenterClientSecret, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", form, SecretStore.Masked, new Confirmation(null), Ct));

        // Compared with what's saved now, the page knows its form needs the secret again, even as a public client.
        var (saved, hasSecret) = await OidcAdminActions.SavedProviderAsync(_test.Scopes, "keycloak", Ct);
        Assert.True(hasSecret);
        Assert.True(CredentialBindings.NeedsSecretsAgain("oidc.keycloak", saved, form));
    }

    [Fact]
    public async Task Only_admins_switch_a_provider_to_public_client_mode_and_only_to_known_modes()
    {
        await _test.ConfigureAsync();
        var coAdmin = await CallerAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin));
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        OidcProviderSettings Mode(string clientAuth, string expires = "") =>
            new() { Enabled = true, ClientId = FakeIdp.ClientId, DiscoveryUrl = FakeIdp.DiscoveryUrl, ClientAuth = clientAuth, ClientSecretExpires = expires };

        Assert.Equal(OidcAdminActions.AdminOnly, await OidcAdminActions.SaveProviderAsync(_test.Scopes, coAdmin, "keycloak", Mode(OidcProviderSettings.AuthNone), SecretStore.Masked, new Confirmation(null), Ct));
        // Only Entra signs with HomePort's certificate.
        Assert.Equal(OidcAdminActions.UnknownClientAuth, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", Mode(OidcProviderSettings.AuthCertificate), SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Equal(OidcAdminActions.UnknownClientAuth, await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", Mode("NONE"), SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Equal(OidcProviderSettings.AuthSecret, (await StoredProviderAsync()).ClientAuth);

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", Mode(OidcProviderSettings.AuthSecret, "2027-01-31"), SecretStore.Masked, new Confirmation(null), Ct));
        Assert.Equal("2027-01-31", (await StoredProviderAsync()).ClientSecretExpires);

        // A public client has no secret, so the expiry is cleared rather than warned about.
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_test.Scopes, admin, "keycloak", Mode(OidcProviderSettings.AuthNone, "2027-01-31"), SecretStore.Masked, new Confirmation(null), Ct));
        var stored = await StoredProviderAsync();
        Assert.True(stored.IsPublicClient);
        Assert.Empty(stored.ClientSecretExpires);
    }

    private async Task<OidcProviderSettings> StoredProviderAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>("oidc.keycloak", Ct);
    }

    [Fact]
    public async Task Saving_the_same_values_again_after_someone_elses_change_writes_them()
    {
        await _test.ConfigureAsync();
        var admin = await CallerAsync(await _test.AddUserAsync("root", GroupLevels.Admin));
        var mine = await GlobalAsync();
        mine.AutoCreateUsers = false;
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, admin, mine, new Confirmation(null), Ct));

        // Another admin turns it back on; this page then saves its (unchanged) form again.
        await _test.WithDbAsync(db => db.Settings.Where(s => s.Name == OidcSettings.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Json, "{\"enabled\":true,\"autoCreateUsers\":true}"), Ct));
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(_test.Scopes, admin, mine, new Confirmation(null), Ct));

        Assert.False((await GlobalAsync()).AutoCreateUsers);
    }

    private async Task<(string ClientId, string? Secret)> ProviderAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var provider = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>("oidc.keycloak", Ct);
        return (provider.ClientId, await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("oidc.keycloak.clientSecret", Ct));
    }

    /// <summary>The user as an open admin page knows them, with a real session.</summary>
    // These tests are about the settings, not confirming them (StepUpGapsTests).
    private async Task<CurrentUser> CallerAsync(User user)
    {
        await _test.NoSecondFactorAsync();
        var sessionId = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        // They just confirmed it's them, for the sign-in settings.
        Confirmed.WithPassword(_test.App.Services, sessionId, user.SecurityStamp);
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private async Task<string?> SaveGlobalAsync(CurrentUser caller, Action<OidcSettings> change)
    {
        var submitted = await GlobalAsync();
        change(submitted);
        return await OidcAdminActions.SaveGlobalAsync(_test.Scopes, caller, submitted, new Confirmation(null), Ct);
    }

    private async Task<OidcSettings> GlobalAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Ct);
    }
}
