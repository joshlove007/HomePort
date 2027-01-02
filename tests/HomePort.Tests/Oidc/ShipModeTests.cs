using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Import;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>What people and Admins can and can't do here while HomePort follows SHIP.</summary>
public sealed partial class ShipModeTests : IDisposable
{
    private const string Password = "Correct-horse-1";

    // What a provider set up by the tests has.
    private static readonly string Connection = OidcConnection.IdOf(new OidcProviderSettings());

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeShipFeed Ship => _test.Ship;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("link")]
    [InlineData("old link")]
    [InlineData("directory id")]
    [InlineData("followed")]
    public async Task Ships_id_finds_the_account_whatever_its_name(string by)
    {
        var id = Ship.Person("alexandra", email: "new@example.com");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, "old@example.com", u => u.DirectoryObjectId = by == "directory id" ? id : null);
        await StartAsync();
        await _test.WithDbAsync(async db =>
        {
            if (by.EndsWith("link", StringComparison.Ordinal))
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = OidcPresets.Ship, Issuer = by == "link" ? FakeIdp.Issuer : "https://old.example.com", Subject = id.ToString(), UserId = user.Id, Linked = DateTime.UtcNow });
            }
            else if (by == "followed")
            {
                db.ShipAccounts.Add(new ShipAccount { UserId = user.Id, ShipId = id });
            }

            return await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(user.Id, await SignInAsync(id, "alexandra"));

        var link = await _test.WithDbAsync(db => db.ExternalLogins.AsNoTracking().SingleAsync(Ct));
        Assert.Equal((user.Id, FakeIdp.Issuer, id.ToString()), (link.UserId, link.Issuer, link.Subject));
        // Names and levels never come from the token.
        var after = await UserAsync(user.Id);
        Assert.Equal(("alex", "old@example.com", GroupLevels.User), (after.Username, after.Email, after.GroupId));
    }

    [Fact]
    public async Task A_matching_name_or_address_alone_never_signs_in_as_an_account()
    {
        var id = Ship.Person("alex", email: "alex@example.com");
        await _test.AddUserAsync("alex", GroupLevels.Admin, "alex@example.com");
        await StartAsync();

        Assert.Null(await SignInAsync(id, "alex", "alex@example.com"));
        Assert.Empty(await _test.WithDbAsync(db => db.ExternalLogins.ToListAsync(Ct)));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("locked")]
    [InlineData("removed")]
    [InlineData("unknown")]
    [InlineData("disabled here")]
    public async Task Whoever_ship_or_an_admin_keeps_out_stays_out_from_the_next_sign_in(string state)
    {
        var id = Ship.Person("alex");
        Ship.Person("robin");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.Disabled) = (id, state == "disabled here"));
        await StartAsync();
        var item = Ship.Items.Single(i => (string)i["id"]! == id.ToString());
        switch (state)
        {
            case "disabled":
                item["enabled"] = false;
                break;
            case "locked":
                item["locked"] = true;
                break;
            case "removed":
                Ship.Reasons[id] = "deleted";
                Ship.Items.Remove(item);
                break;
        }

        _test.Time.Offset += TimeSpan.FromSeconds(10);
        Assert.Null(await SignInAsync(state == "unknown" ? Guid.NewGuid() : id, "alex"));
        Assert.Equal(0, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.UserId == user.Id, Ct)));
    }

    /// <summary>
    /// Nobody comes in, or up, while HomePort can't tell whether it follows SHIP: not with SHIP, another provider or a password, and no
    /// Admin enables or promotes anybody by hand.
    /// </summary>
    [Theory]
    [InlineData("{")]
    [InlineData("""{"on":"yes","issuer":"https://id.example.test"}""")]
    [InlineData("""{"on":true,"links":[]}""")]
    public async Task While_its_settings_cant_be_read_nobody_gets_in_or_up(string json)
    {
        var (here, gone) = (Ship.Person("alex"), Ship.Person("robin"));
        var local = await _test.AddUserAsync("emergency", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        var boss = await _test.AddUserAsync("boss", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = here);
        var robin = await _test.AddUserAsync("robin", GroupLevels.User, change: u => (u.DirectoryObjectId, u.Disabled) = (gone, true));
        // An Admin's own block, where SHIP would say yes.
        var blocked = Ship.Person("pat");
        var pat = await _test.AddUserAsync("pat", GroupLevels.User, change: u => (u.DirectoryObjectId, u.Disabled) = (blocked, true));
        await _test.ConfigureAsync("keycloak");
        await StartAsync();
        await _test.WithDbAsync(async db =>
        {
            // In the providers' own mapping everybody would be an Admin.
            var store = new SettingsStore(db, _test.Time);
            var global = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
            (global.UpdateGroupsOnLogin, global.DefaultGroupId, global.AutoCreateUsers) = (true, GroupLevels.Admin, true);
            await store.SaveAsync(OidcSettings.Section, global, Ct);
            await db.ShipAccounts.Where(a => a.UserId == robin.Id).ExecuteDeleteAsync(Ct);
            db.ShipAccounts.Add(new ShipAccount { UserId = robin.Id, ShipId = gone, BlockedReason = ShipReasons.Disabled });
            await db.Settings.Where(s => s.Name == ShipDirectorySettings.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Json, json), Ct);
            return await db.SaveChangesAsync(Ct);
        });
        await LinkAsync(alex.Id, here);
        await LinkAsync(alex.Id, here, "keycloak");
        await LinkAsync(robin.Id, gone);

        Assert.Null(await SignInAsync(here, "alex"));
        Assert.Null(await SignInAsync(gone, "robin"));
        Assert.Null(await SignInAsync(Guid.NewGuid(), "somebody"));
        _test.SignIns.Clear();
        _test.Idp.Claims = FakeIdp.Person(here.ToString(), "alex", null);
        using (var client = _test.Client())
        using (await _test.SignInAsync(client, "keycloak"))
        {
            Assert.Empty(_test.SignIns);
        }

        await _test.WithDbAsync(async db =>
        {
            Assert.True(await ShipMode.IsOnAsync(db, Ct));
            var enables = await ShipFollower.EnablesAsync(db, _test.Time, Ct);
            Assert.NotNull(enables[robin.Id].Refusal);
            Assert.Contains("can't read", enables[pat.Id].Refusal!.Message, StringComparison.Ordinal);
            Assert.Equal(ShipMode.KeepLocalAccount, await ShipMode.CheckDeleteAsync(db, await db.Users.SingleAsync(u => u.Id == local.Id, Ct), Ct));
            return true;
        });
        Assert.Equal((GroupLevels.User, false), await UserAsync(alex.Id) is var a ? (a.GroupId, a.Disabled) : default);
        Assert.Equal((GroupLevels.User, true), await UserAsync(robin.Id) is var r ? (r.GroupId, r.Disabled) : default);
        Assert.Equal(GroupLevels.Admin, (await UserAsync(boss.Id)).GroupId);
        Assert.Equal(5, await _test.WithDbAsync(db => db.Users.CountAsync(Ct)));
    }

    [Fact]
    public async Task With_ship_feed_down_the_last_good_copy_still_lets_people_in()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        _test.Time.Offset += TimeSpan.FromMinutes(2);
        Ship.Instead = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        Assert.Equal(user.Id, await SignInAsync(id, "alex"));
    }

    [Fact]
    public async Task Another_provider_signs_nobody_in()
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl = "https://other.test/.well-known/openid-configuration");
        await _test.WithDbAsync(async db =>
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            var identity = new OidcIdentity(FakeIdp.Issuer, id.ToString(), "alex", null, null, []);
            var error = await Assert.ThrowsAsync<OidcSignInException>(() => ShipAccountSignIn.FindAsync(scope.ServiceProvider, db, "keycloak", Connection, identity, DateTime.UtcNow, Ct));
            Assert.Contains("sign in with SHIP", error.Message, StringComparison.Ordinal);
            return true;
        });
    }

    [Fact]
    public async Task A_right_password_is_refused_and_works_again_once_its_off()
    {
        Ship.Person("robin");
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartAsync();
        using var client = _test.Client();

        using (var refused = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alex"), ("password", Password)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        await SetAsync(on: false);
        using var works = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alex"), ("password", Password));
        Assert.Equal(HttpStatusCode.OK, works.StatusCode);
    }

    [Fact]
    public async Task The_local_account_still_signs_in_and_the_page_shows_only_ship_and_the_way_to_it()
    {
        Ship.Person("robin");
        var secret = Totp.NewSecret();
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
                async () => (await LocalAccount.SaveAsync(AdminCall.ForCommandLine(scope.ServiceProvider), "rescue", Password, secret, null, null, Ct)).Error, Ct));
        }

        await StartAsync();
        using var client = _test.Client();
        var page = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        Assert.Contains("/api/v2/oidc/ship/authorize", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"{LocalAccount.SignInPath}\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Password\"", page, StringComparison.Ordinal);

        var path = new Uri(LocalAccount.SignInPath, UriKind.Relative);
        using var response = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), path, await client.GetStringAsync(path, Ct), "signin-local",
            ("Username", "rescue"), ("Password", Password), ("Code", Totp.Code(secret, Totp.StepAt(_test.Time.GetUtcNow()))));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task Letting_somebody_in_changes_only_that()
    {
        var id = Ship.Person("alex", email: "alex@example.com");
        var family = Ship.Group("Family", [id]);
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        // The second address became the primary one in SHIP, and is still kept as another one too.
        const string others = "alex@example.com\nhome@example.com";
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.Email, u.OtherEmails, u.Locked, u.Disabled) = (id, "alex@example.com", others, true, true));
        var blocked = await _test.AddUserAsync("robin", GroupLevels.User, change: u => (u.Disabled, u.Locked) = (true, true));
        var admin = await _test.AddUserAsync("sam", GroupLevels.Admin, change: u => u.Locked = true);
        await StartAsync();
        await _test.WithDbAsync(async db =>
        {
            await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section,
                new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer, Links = [new ShipLevelLink { GroupId = GroupLevels.User, ShipGroupId = family }] }, Ct);
            return true;
        });
        var caller = new CurrentUser(root.Id, root.Username, root.GroupId, null);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.ShipAccounts.Add(new ShipAccount { UserId = blocked.Id, BlockedReason = ShipReasons.Unmatched });
        await db.SaveChangesAsync(Ct);

        Assert.Null(await UserFormSave.LetInAsync(scope.ServiceProvider, caller, alex.Id, unlock: true, _test.Time, Ct));
        var now = await db.Users.AsNoTracking().SingleAsync(u => u.Id == alex.Id, Ct);
        Assert.Equal((false, true, "alex@example.com", others), (now.Locked, now.Disabled, now.Email, now.OtherEmails));
        Assert.Null(await UserFormSave.LetInAsync(scope.ServiceProvider, caller, alex.Id, unlock: false, _test.Time, Ct));
        now = await db.Users.AsNoTracking().SingleAsync(u => u.Id == alex.Id, Ct);
        Assert.Equal((false, false, "alex@example.com", others), (now.Locked, now.Disabled, now.Email, now.OtherEmails));
        Assert.Equal(2, await db.AuditLog.CountAsync(a => a.Action == "user.update" && a.Detail!.Contains("alex"), Ct));

        // What SHIP blocks stays blocked, and a Co-Admin can't let an Admin in.
        Assert.Equal(ShipMode.Code, (await UserFormSave.LetInAsync(scope.ServiceProvider, caller, blocked.Id, unlock: false, _test.Time, Ct))?.Code);
        var helper = new CurrentUser(alex.Id, alex.Username, GroupLevels.CoAdmin, null);
        Assert.NotNull(await UserFormSave.LetInAsync(scope.ServiceProvider, helper, admin.Id, unlock: true, _test.Time, Ct));
        Assert.True(await db.Users.AsNoTracking().Where(u => u.Id == blocked.Id).Select(u => u.Disabled).SingleAsync(Ct));
        Assert.True(await db.Users.AsNoTracking().Where(u => u.Id == admin.Id).Select(u => u.Locked).SingleAsync(Ct));
    }

    [Fact]
    public async Task Admins_cant_add_change_or_delete_what_ship_decides()
    {
        var id = Ship.Person("alex");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        var blocked = await _test.AddUserAsync("robin", GroupLevels.User, change: u => u.Disabled = true);
        await StartAsync();
        var caller = new CurrentUser(root.Id, root.Username, root.GroupId, null);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        db.ShipAccounts.AddRange(new ShipAccount { UserId = alex.Id, ShipId = id }, new ShipAccount { UserId = blocked.Id, BlockedReason = ShipReasons.Unmatched });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(ShipMode.AddInShip, await UserFormSave.CreateAsync(db, caller, new UserForm { Username = "sam", Password = Password, GroupId = GroupLevels.User }, _test.Time, 8, Ct));
        Assert.Equal(ShipMode.LevelFromShip, await UserRules.CheckGroupChangeAsync(db, caller, alex, GroupLevels.PowerUser, Ct));
        Assert.Equal(ShipMode.PasswordInShip, await UserFormSave.SetPasswordAsync(db, caller, alex.Id, Password, _test.Time, Ct));
        Assert.Equal(ShipMode.DeleteInShip, await UserFormSave.DeleteAsync(db, caller, alex.Id, _test.Time, Ct));
        var enable = UserForm.From(blocked);
        enable.Disabled = false;
        Assert.Equal(ShipMode.Code, (await UserFormSave.UpdateAsync(db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), caller, blocked.Id, enable, _test.Time, Ct))?.Code);
        Assert.Equal(
            new[] { IdentityField.DisplayName, IdentityField.Email, IdentityField.Username }.Order(),
            (await UserIdentity.ManagedFieldsAsync(db, alex.Id, Ct)).Keys.Order());
        // Somebody SHIP doesn't know can go for good.
        Assert.Null(await UserFormSave.DeleteAsync(db, caller, blocked.Id, _test.Time, Ct));
    }

    [Fact]
    public async Task Nobody_gets_an_account_another_way()
    {
        Ship.Person("robin");
        await StartAsync();
        await using var scope = _test.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        await store.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false }, Ct);

        Assert.False(await InviteRules.IsOfferedAsync(services, Ct));
        Assert.False(await PasswordRecovery.IsAvailableAsync(services, Ct));
        Assert.False((await Registration.StateAsync(services, Ct)).Open);
    }

    /// <summary>
    /// The same cases as the preview's, on real accounts brought to what the case says must become of them. Nobody gets
    /// into an account that isn't theirs, or that nobody can say whose it is.
    /// </summary>
    [Fact]
    public async Task The_shared_rules_hold_for_signing_in()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        await SetAsync(on: true);
        // The copy decides then, and each case brings its own.
        Ship.Instead = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var wrong = new List<string>();
        foreach (var name in ShipRuleCases.Names.Select(row => row.Data))
        {
            using var rule = ShipRuleCases.Get(name);
            var ids = await PrepareAsync(rule);
            foreach (var person in rule.Ship.Snapshot().People.Values)
            {
                int? got = null;
                await using (var scope = _test.App.Services.CreateAsyncScope())
                {
                    var identity = new OidcIdentity(FakeIdp.Issuer, person.Id.ToString(), person.Username, null, null, []);
                    try
                    {
                        got = (await ShipAccountSignIn.FindAsync(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomePortDb>(), OidcPresets.Ship, Connection, identity, DateTime.UtcNow, Ct)).Id;
                    }
                    catch (OidcSignInException)
                    {
                    }
                }

                var theirs = rule.Expected.Where(e => e.Value.Person == person.Id && e.Value.Level is not null).ToList();
                var sure = theirs.Where(e => !e.Value.Conflict).Select(e => (int?)ids[e.Key]).SingleOrDefault();
                if (sure is not null ? got != sure : got is not null && theirs.All(e => ids[e.Key] != got))
                {
                    wrong.Add($"{name}: {person.Username} got {got?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "nothing"}");
                }
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public async Task An_account_tied_to_two_people_signs_neither_in()
    {
        var alex = Ship.Person("alex");
        var zed = Ship.Person("zed");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = zed);
        await StartAsync();
        await LinkAsync(user.Id, alex);

        Assert.Null(await SignInAsync(alex, "alex"));
        Assert.Null(await SignInAsync(zed, "zed"));
    }

    [Fact]
    public async Task Ships_second_step_is_enough_and_without_one_the_code_is_still_asked()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await SetSecretAsync(PasswordSignIn.TotpSecretName(user.Id), Totp.NewSecret());
        await StartAsync(p => (p.TrustProviderTwoFactor, p.TwoFactor) = (false, OidcProviderSettings.TwoFactorAdmins));

        Assert.Null(await SignInAsync(id, "alex", amr: ["pwd"]));
        Assert.Equal(user.Id, await SignInAsync(id, "alex", amr: ["pwd", "mfa"]));
        Assert.Equal(OidcAssurance.ByProvider, await _test.WithDbAsync(db => db.Sessions.Select(s => s.SecondFactor).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_password_sign_in_waiting_for_its_code_cant_finish_once_its_on()
    {
        Ship.Person("robin");
        var secret = Totp.NewSecret();
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await SetSecretAsync(PasswordSignIn.TotpSecretName(user.Id), secret);
        await StartAsync();
        await SetAsync(on: false);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var signIn = scope.ServiceProvider.GetRequiredService<PasswordSignIn>();
        var settings = await signIn.GetSettingsAsync(Ct);
        var check = await signIn.CheckPasswordAsync(http, settings, "alex", Password, Ct);
        Assert.Equal(SignInStatus.Success, check.Status);

        await SetAsync(on: true);

        Assert.False(await signIn.CompleteAsync(http, settings, check, Password, remember: false, Ct));
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(s => !s.Revoked, Ct)));
    }

    [Fact]
    public async Task Importing_and_other_ways_in_are_refused_on_the_command_line_too()
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.PasswordHash) = (id, UserRules.HashPassword(u, Password)));
        await StartAsync();

        var (report, error) = await ImportRunner.RunAsync(_test.Scopes, apply: true, "nowhere.db", "nowhere.php", "nowhere", new HomePort.Import.ImportOptions(), Ct);
        Assert.Null(report);
        Assert.Equal(ShipMode.NoImport, error);

        Assert.Contains(ShipMode.OnlyShip, await CommandAsync("make-local", "alex"), StringComparison.Ordinal);
        Assert.Contains(ShipMode.OnlyShip, await CommandAsync("link-ldap", "alex"), StringComparison.Ordinal);
        Assert.Contains(ShipMode.OnlyShip, await CommandAsync("link-oidc", "alex", "keycloak", "sub-1", "--issuer", "https://other.example.com"), StringComparison.Ordinal);
        Assert.Contains("Linked alex", await CommandAsync("link-oidc", "alex", OidcPresets.Ship, id.ToString(), "--issuer", FakeIdp.Issuer), StringComparison.Ordinal);
        Assert.Equal(id, (await UserAsync(1)).DirectoryObjectId);
    }

    [Fact]
    public async Task Linking_by_hand_never_ties_an_account_to_somebody_else()
    {
        var alex = Ship.Person("alex");
        var zed = Ship.Person("zed");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = alex);
        var free = await _test.AddUserAsync("free", GroupLevels.User);
        await StartAsync();
        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        Task LinkByHandAsync(Guid id, int userId, string provider = OidcPresets.Ship) =>
            ShipAccountSignIn.CheckLinkAsync(db, provider, new OidcIdentity(FakeIdp.Issuer, id.ToString(), "x", null, null, []), userId, Ct);

        await LinkByHandAsync(alex, user.Id);
        await LinkByHandAsync(zed, free.Id);
        await Assert.ThrowsAsync<OidcSignInException>(() => LinkByHandAsync(zed, user.Id));
        await Assert.ThrowsAsync<OidcSignInException>(() => LinkByHandAsync(alex, free.Id));
        await Assert.ThrowsAsync<OidcSignInException>(() => LinkByHandAsync(alex, user.Id, "keycloak"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_pages_say_what_is_done_in_ship_only_while_its_on(bool on)
    {
        var id = Ship.Person("alex", enabled: false);
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.Disabled) = (id, true));
        await StartAsync();
        await _test.WithDbAsync(async db =>
        {
            (await db.ShipAccounts.SingleAsync(a => a.UserId == alex.Id, Ct)).BlockedReason = ShipReasons.Disabled;
            return await db.SaveChangesAsync(Ct);
        });
        using var client = await _test.SignedInClientAsync(root);
        await SetAsync(on);

        var pages = new Dictionary<string, string>();
        foreach (var path in new[] { "/admin/users", "/admin/plugins/invites", "/admin/recovery" })
        {
            pages[path] = await client.GetStringAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(on, pages[path].Contains("Open SHIP", StringComparison.Ordinal));
        }

        Assert.Equal(!on, pages["/admin/users"].Contains("Add user", StringComparison.Ordinal));
        Assert.Contains(">Disabled</span>", pages["/admin/users"], StringComparison.Ordinal);
        Assert.DoesNotContain("Disabled in SHIP", pages["/admin/users"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_its_off_nothing_is_different_even_with_everything_from_before_still_there()
    {
        var id = Ship.Person("alex");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, change: u => (u.DirectoryObjectId, u.PasswordHash) = (id, UserRules.HashPassword(u, Password)));
        var blocked = await _test.AddUserAsync("robin", GroupLevels.User, change: u => u.Disabled = true);
        await StartAsync(p => p.TrustUsernames = true);
        await SetAsync(on: false);
        var caller = new CurrentUser(root.Id, root.Username, root.GroupId, null);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        db.ShipAccounts.AddRange(new ShipAccount { UserId = alex.Id, ShipId = id }, new ShipAccount { UserId = blocked.Id, ShipId = Guid.NewGuid(), BlockedReason = ShipReasons.Disabled });
        await db.SaveChangesAsync(Ct);
        var outbox = services.GetRequiredService<HomePort.Web.Mail.MailOutbox>();

        Assert.Null(await ShipMode.AddressAsync(db, Ct));
        Assert.Empty(await UserIdentity.ManagedFieldsAsync(db, alex.Id, Ct));
        Assert.Null(await UserFormSave.CreateAsync(db, caller, new UserForm { Username = "sam", Password = Password, GroupId = GroupLevels.User }, _test.Time, 8, Ct));
        var form = UserForm.From(alex);
        (form.Username, form.Email, form.DisplayName, form.GroupId) = ("alexandra", "alexandra@example.com", "Alexandra", GroupLevels.PowerUser);
        Assert.Null(await UserFormSave.UpdateAsync(db, outbox, caller, alex.Id, form, _test.Time, Ct));
        Assert.Null(await UserFormSave.SetPasswordAsync(db, caller, alex.Id, Password + "2", _test.Time, Ct));
        var enable = UserForm.From(blocked);
        enable.Disabled = false;
        Assert.Null(await UserFormSave.UpdateAsync(db, outbox, caller, blocked.Id, enable, _test.Time, Ct));
        Assert.Null(await UserFormSave.DeleteAsync(db, caller, blocked.Id, _test.Time, Ct));
        await services.GetRequiredService<SettingsStore>().SaveAsync(
            SelfServiceSettings.Section, new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false }, Ct);
        Assert.True((await Registration.StateAsync(services, Ct)).Open);

        using var client = _test.Client();
        using var login = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alexandra"), ("password", Password + "2"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var signedOut = _test.Client();
        var page = await signedOut.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        Assert.Contains("name=\"Password\"", page, StringComparison.Ordinal);
        // Without following, the name in the token still links a trusted account, as it always did.
        var newcomer = Guid.NewGuid();
        await _test.AddUserAsync("casey", GroupLevels.User);
        Assert.Equal("casey", (await UserAsync((await SignInAsync(newcomer, "casey"))!.Value)).Username);
    }

    private async Task<Dictionary<int, int>> PrepareAsync(ShipRuleCase rule)
    {
        await _test.WithDbAsync(async db =>
        {
            await db.ShipGroupMembers.ExecuteDeleteAsync(Ct);
            await db.ShipGroups.ExecuteDeleteAsync(Ct);
            await db.ShipPeople.ExecuteDeleteAsync(Ct);
            await db.ShipAccounts.ExecuteDeleteAsync(Ct);
            await db.ExternalLogins.ExecuteDeleteAsync(Ct);
            await db.Users.ExecuteDeleteAsync(Ct);
            await ShipCopy.WriteAsync(db, await ShipCopy.CompareAsync(db, rule.Ship.Snapshot(), DateTime.UtcNow, Ct), Ct);
            return true;
        });
        var ids = new Dictionary<int, int>();
        foreach (var account in rule.Accounts)
        {
            var expected = rule.Expected.GetValueOrDefault(account.Id) ?? new ShipRuleExpected(account.GroupId, null);
            var user = await _test.AddUserAsync(account.Username, expected.Level ?? account.GroupId,
                change: u => (u.DirectoryObjectId, u.Disabled, u.IdentifiersTrusted) = (account.DirectoryId, expected.Level is null, account.NameTrusted));
            ids[account.Id] = user.Id;
            // An account keeps one link for each provider, and what counts for these is the address.
            foreach (var id in account.ShipIds)
            {
                await LinkAsync(user.Id, id, $"by-hand-{Guid.NewGuid():N}");
            }

            // For the same reason there is only ever one link from an old address.
            foreach (var id in account.OldShipIds.Take(1))
            {
                await LinkAsync(user.Id, id, issuer: "https://old.example.com");
            }

            if (expected is { Person: { } person, Conflict: false, Level: not null })
            {
                await _test.WithDbAsync(async db =>
                {
                    db.ShipAccounts.Add(new ShipAccount { UserId = user.Id, ShipId = person });
                    return await db.SaveChangesAsync(Ct);
                });
            }
        }

        return ids;
    }

    private Task<int> LinkAsync(int userId, Guid id, string provider = OidcPresets.Ship, string issuer = FakeIdp.Issuer) => _test.WithDbAsync(async db =>
    {
        db.ExternalLogins.Add(new ExternalLogin { Provider = provider, Issuer = issuer, Subject = id.ToString(), UserId = userId, Linked = DateTime.UtcNow });
        return await db.SaveChangesAsync(Ct);
    });

    private async Task SetSecretAsync(string name, string value)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Ct);
    }

    private async Task<string> CommandAsync(params string[] args)
    {
        using var output = new StringWriter();
        await AdminCommands.RunAsync(AdminCommands.Parse(args)!, _test.App.Services, TextReader.Null, output);
        return output.ToString();
    }

    private async Task StartAsync(Action<OidcProviderSettings>? provider = null)
    {
        await _test.ConfigureAsync(OidcPresets.Ship, provider: provider);
        await SetAsync(on: true);
        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
    }

    private Task<bool> SetAsync(bool on, string issuer = FakeIdp.Issuer) => _test.WithDbAsync(async db =>
    {
        await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = on, Issuer = issuer }, Ct);
        return true;
    });

    // Who got a session, or null.
    private async Task<int?> SignInAsync(Guid id, string username, string? email = null, string[]? amr = null)
    {
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), username, email);
        if (amr is not null)
        {
            _test.Idp.Claims["amr"] = amr;
        }

        _test.SignIns.Clear();
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        return _test.SignIns.SingleOrDefault()?.User.Id;
    }

    private Task<User> UserAsync(int id) => _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));
}
