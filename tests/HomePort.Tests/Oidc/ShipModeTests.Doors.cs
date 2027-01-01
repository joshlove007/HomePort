using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Tests.AdminApi;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Import;
using HomePort.Web.Mail;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Oidc;

/// <summary>
/// Every other way in or to an account, tried while HomePort follows SHIP and again once it doesn't, so each one fails
/// without its rule. And what happens when SHIP, or HomePort's copy of it, can't be used.
/// </summary>
public sealed partial class ShipModeTests
{
    private const string OtherShip = "https://other-ship.example.com";

    [Fact]
    public async Task When_ships_answer_cant_be_saved_the_last_good_copy_decides()
    {
        var alex = Ship.Person("alex");
        var robin = Ship.Person("robin", enabled: false);
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = alex);
        await _test.AddUserAsync("robin", GroupLevels.User, change: u => u.DirectoryObjectId = robin);
        await StartAsync();
        // SHIP lets robin in now, but HomePort can't save that.
        Ship.Items.Single(i => (string)i["id"]! == robin.ToString())["enabled"] = true;
        _test.Time.Offset += TimeSpan.FromMinutes(2);
        _test.Saves.Before = data => data.Context!.ChangeTracker.Entries<ShipPersonRow>().Any() ? throw new DbUpdateException("synthetic: the disk is full") : Task.CompletedTask;

        Assert.Equal(user.Id, await SignInAsync(alex, "alex"));
        Assert.Null(await SignInAsync(robin, "robin"));
    }

    [Fact]
    public async Task Whatever_goes_wrong_while_reading_ship_the_last_good_copy_decides_and_the_log_says_so()
    {
        var alex = Ship.Person("alex");
        var robin = Ship.Person("robin", enabled: false);
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = alex);
        await _test.AddUserAsync("robin", GroupLevels.User, change: u => u.DirectoryObjectId = robin);
        await StartAsync();

        Assert.Equal(user.Id, await FindAsync(alex));
        await Assert.ThrowsAsync<OidcSignInException>(() => FindAsync(robin));
        Assert.Contains(_test.Logs.Entries, e => e.Message.Contains("the last good copy decides", StringComparison.Ordinal));

        async Task<int> FindAsync(Guid id)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            var services = new BrokenSync(scope.ServiceProvider);
            return (await ShipAccountSignIn.FindAsync(services, scope.ServiceProvider.GetRequiredService<HomePortDb>(), OidcPresets.Ship, Connection, Identity(id), DateTime.UtcNow, Ct)).Id;
        }
    }

    [Fact]
    public async Task An_answer_from_another_connection_links_nobody()
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        await using var scope = _test.App.Services.CreateAsyncScope();

        await Assert.ThrowsAsync<OidcConnectionChangedException>(() => ShipAccountSignIn.FindAsync(
            scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomePortDb>(), OidcPresets.Ship, "another", Identity(id), DateTime.UtcNow, Ct));

        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Without_any_copy_nobody_gets_in_and_the_answer_names_the_local_account()
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await _test.ConfigureAsync(OidcPresets.Ship);
        await SetAsync(on: true);
        Ship.Instead = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        await using var scope = _test.App.Services.CreateAsyncScope();

        var error = await Assert.ThrowsAsync<OidcSignInException>(() =>
            ShipAccountSignIn.FindAsync(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomePortDb>(), OidcPresets.Ship, Connection, Identity(id), DateTime.UtcNow, Ct));

        Assert.Contains(LocalAccount.SignInPath, error.Message, StringComparison.Ordinal);
        Assert.Null(await SignInAsync(id, "alex"));
    }

    [Theory]
    [InlineData(FakeIdp.Issuer, true)]
    [InlineData(FakeIdp.Issuer + "/", false)]
    [InlineData(OtherShip, false)]
    public async Task Only_the_exact_ship_homeport_follows_signs_people_in(string followed, bool works)
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        await SetAsync(on: true, followed);

        Assert.Equal(works ? user.Id : null, await SignInAsync(id, "alex"));

        await using var scope = _test.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        Assert.Equal(works, await ShipMode.IsShipAsync(db, OidcPresets.Ship, FakeIdp.Issuer, Ct));
        // Its provider is set up for the right address, but the token is somebody else's.
        Assert.False(await ShipMode.IsShipAsync(db, OidcPresets.Ship, OtherShip + "/x", Ct));
        if (followed == OtherShip)
        {
            Assert.Contains(OtherShip, await ShipMode.AddressProblemAsync(db, Ct), StringComparison.Ordinal);
            using var client = _test.Client();
            var page = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
            Assert.DoesNotContain("/oidc/ship/authorize", page, StringComparison.Ordinal);
            Assert.Contains("Local account", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Only_the_followed_ships_second_step_confirms_a_sensitive_action()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => p.TrustProviderTwoFactor = false);
        Assert.Equal(user.Id, await SignInAsync(id, "alex", amr: ["pwd", "mfa"]));
        // Linked before the session began, as at every later sign-in.
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        await _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));

        Assert.Equal(OidcPresets.Ship, (await CountingAsync())?.Id);
        await SetAsync(on: true, OtherShip);
        Assert.Null(await CountingAsync());

        async Task<StepUpProvider?> CountingAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            var session = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Sessions.AsNoTracking().SingleAsync(Ct);
            return (await StepUp.SecondStepProvidersAsync(scope.ServiceProvider, user.Id, session.Id, Ct)).SingleOrDefault();
        }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task Confirming_with_ship_works_whatever_the_providers_switch_says_while_its_on(bool on, bool trusted, bool works)
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => p.TrustProviderTwoFactor = trusted);
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        _test.Idp.Claims["amr"] = new[] { "pwd", "mfa" };
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using var client = _test.Client();
        using (await _test.SignInAsync(client, OidcPresets.Ship))
        {
        }

        await SetAsync(on);
        // As at every later sign-in: linked, and the settings saved, before the session began.
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        await _test.WithDbAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));

        using var start = await client.GetAsync(new Uri("/oidc/ship/confirm?rd=%2Fadmin%2Fusers", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;
        Assert.Equal(works, authorize.OriginalString.StartsWith(FakeIdp.Issuer + "/authorize", StringComparison.Ordinal));
        if (works)
        {
            var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
            using var back = await client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?code={_test.Idp.Approve(authorize)}&state={state}", UriKind.Relative), Ct);
            Assert.DoesNotContain("mfa", back.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        // The sign-in itself, with its second step, only counts for changes where SHIP's second step does.
        var session = await _test.WithDbAsync(db => db.Sessions.AsNoTracking().Include(s => s.User).SingleAsync(Ct));
        Assert.Equal(works ? "mfa:ship" : "in:ship", session.ConfirmedProvider?.Split('#')[0]);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(session.UserId, "alex", GroupLevels.Admin, session.Id));
        SignInProof.UsedUp(scope.ServiceProvider, call.Caller);
        foreach (var need in new[] { ConfirmNeed.Any, ConfirmNeed.SecondStep })
        {
            Assert.Equal(works ? null : "stepup.needs-2fa", (await SignInProof.RequireAsync(call, ConfirmGroup.SignIn, null, "test-code", Ct, need))?.Code);
        }
    }

    [Theory]
    [InlineData(FakeIdp.Issuer, false)]
    [InlineData(OtherShip, true)]
    public async Task A_session_from_another_provider_ends_at_its_next_check(string followed, bool ends)
    {
        var id = Ship.Person("alex");
        await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync(p => p.RecheckHours = 4);
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), "alex", null);
        using var client = _test.Client();
        using (await _test.SignInAsync(client, OidcPresets.Ship))
        {
        }

        await SetAsync(on: true, followed);
        _test.Time.Offset += TimeSpan.FromHours(5);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account/security", UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add("Sec-Fetch-Mode", "navigate");
        request.Headers.Add("Sec-Fetch-Dest", "document");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(ends ? AuthSetup.SignInPath : FakeIdp.Issuer + "/authorize", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Equal(ends, await _test.WithDbAsync(db => db.Sessions.Select(s => s.Revoked).SingleAsync(Ct)));
    }

    [Fact]
    public async Task A_provider_sign_in_waiting_for_its_code_cant_finish_once_its_on()
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = id);
        await StartAsync();
        await LinkAsync(user.Id, id, "keycloak", OtherShip);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var tracked = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.SingleAsync(u => u.Id == user.Id, Ct);
        // Nothing is saved for it here.
        var connection = OidcConnection.IdOf(new OidcProviderSettings());
        Task<bool> FinishAsync() => OidcFlow.FinishSignInAsync(
            http, tracked, new OidcSessionInfo("keycloak", null, null, null, null, OidcAssurance.ByHomePort, null), [],
            new OidcAccountUpdate(OtherShip, id.ToString(), connection, null, false, _test.Time.GetUtcNow().AddMinutes(-1)), tracked.SecurityStamp, Ct);

        await Assert.ThrowsAsync<OidcSignInException>(FinishAsync);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));

        await SetAsync(on: false);
        Assert.True(await FinishAsync());
    }

    [Fact]
    public async Task Invites_registration_and_reset_links_from_before_work_only_while_its_off()
    {
        Ship.Person("robin");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, "alex@example.com", u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartAsync();
        await SetAsync(on: false);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            await store.SaveAsync(InvitesSettings.Section, new InvitesSettings { Enabled = true }, Ct);
            await store.SaveAsync(SelfServiceSettings.Section,
                new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false, RecoveryEnabled = true }, Ct);
            await store.SaveAsync(MailSettings.Section,
                new MailSettings { Host = "smtp.example.com", FromAddress = "homeport@example.com", PortalUrl = "https://portal.example.com" }, Ct);
        }

        string code, token = string.Empty;
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var (created, error) = await InviteRules.CreateAsync(
                scope.ServiceProvider, new CurrentUser(root.Id, root.Username, root.GroupId, null), new InviteRequest(null, null, GroupLevels.User, null, null, false), Ct);
            Assert.Null(error);
            code = created!.Code;
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            token = AccountTokens.Issue(db,
                new AccountToken { Purpose = AccountToken.ResetPurpose, TokenHash = string.Empty, UserId = alex.Id, Email = "alex@example.com", SecurityStamp = alex.SecurityStamp },
                _test.Time.GetUtcNow().UtcDateTime, AccountTokens.ResetLifetime);
            await db.SaveChangesAsync(Ct);
        }

        await SetAsync(on: true);
        Assert.Equal((RedeemResult.NotOffered, RegistrationResult.NotOffered, ResetResult.InvalidLink), await TryAllAsync());
        Assert.Equal(2, await _test.WithDbAsync(db => db.Users.CountAsync(Ct)));

        await SetAsync(on: false);
        Assert.Equal((RedeemResult.Created, RegistrationResult.Created, ResetResult.Changed), await TryAllAsync());

        async Task<(RedeemResult, RegistrationResult, ResetResult)> TryAllAsync()
        {
            var invited = await WithHttpAsync(async http => (await InviteRules.RedeemAsync(http, new RedeemForm(code, "casey", "casey@example.com", Password, Password), checkOrigin: false)).Result);
            var registered = await WithHttpAsync(http => Registration.RegisterAsync(http, new RegistrationForm("sam", "sam@example.com", Password, Password, null)));
            var reset = await WithHttpAsync(http => PasswordRecovery.ResetAsync(http, token, Password + "2", Password + "2"));
            return (invited, registered, reset);
        }
    }

    [Fact]
    public async Task The_admin_api_refuses_what_the_users_page_refuses()
    {
        var id = Ship.Person("alex");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var alex = await _test.AddUserAsync("alex", GroupLevels.User, "alex@example.com", u => u.DirectoryObjectId = id);
        await StartAsync();
        await _test.WithDbAsync(async db =>
        {
            db.ShipAccounts.Add(new ShipAccount { UserId = alex.Id, ShipId = id });
            return await db.SaveChangesAsync(Ct);
        });
        var token = await TokenAsync(root, AgentScopes.Read, AgentScopes.Users, AgentScopes.AdminHigh);
        var path = $"/api/admin/v1/users/{alex.Id}";
        (HttpMethod Method, string Path, string? Body)[] changes =
        [
            (HttpMethod.Patch, path, $$"""{"group":{{GroupLevels.PowerUser}}}"""),
            (HttpMethod.Patch, path, """{"email":"new@example.com"}"""),
            (HttpMethod.Put, path + "/password", $$"""{"password":"{{Password}}"}"""),
            (HttpMethod.Post, "/api/admin/v1/users", $$"""{"username":"sam","password":"{{Password}}","group":{{GroupLevels.User}}}"""),
            (HttpMethod.Delete, path, null),
        ];

        foreach (var (method, where, body) in changes)
        {
            using var refused = await SendAsync(method, where, token, body);
            Assert.True(refused.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity, $"{method} {where} {body}: {refused.StatusCode}");
        }

        var same = await UserAsync(alex.Id);
        Assert.Equal((GroupLevels.User, "alex@example.com", null), (same.GroupId, same.Email, same.PasswordHash));

        await SetAsync(on: false);
        foreach (var (method, where, body) in changes)
        {
            using var works = await SendAsync(method, where, token, body);
            Assert.True(works.IsSuccessStatusCode, $"{method} {where} {body}: {works.StatusCode} {await works.Content.ReadAsStringAsync(Ct)}");
        }
    }

    [Fact]
    public async Task Open_sessions_and_api_tokens_carry_on_when_its_turned_on_until_the_account_is_disabled()
    {
        Ship.Person("robin");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin);
        var token = await TokenAsync(root, AgentScopes.Read, AgentScopes.Users);
        using var client = await _test.SignedInClientAsync(root);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await BothAsync());

        await StartAsync();
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await BothAsync());

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            (await db.Users.SingleAsync(u => u.Id == root.Id, Ct)).Disabled = true;
            await db.SaveChangesAsync(Ct);
        }

        var (gate, api) = await BothAsync();
        Assert.NotEqual(HttpStatusCode.OK, gate);
        Assert.NotEqual(HttpStatusCode.OK, api);

        async Task<(HttpStatusCode Gate, HttpStatusCode Api)> BothAsync()
        {
            using var gate = await client.GetAsync(new Uri("/api/v2/auth/4", UriKind.Relative), Ct);
            using var api = await SendAsync(HttpMethod.Get, "/api/admin/v1/users", token);
            return (gate.StatusCode, api.StatusCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_directory_sign_in_that_finishes_after_its_turned_on_changes_nothing(bool existing)
    {
        using var directory = new SigninFixture();
        await directory.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldap.example.com"], BaseDn = "dc=example,dc=com" });
        directory.Ldap.Accounts["alex"] = Password;
        directory.Ldap.People["alex"] = new LdapPerson("alex@example.com", "Alex", null, DirectoryObjectId: Guid.NewGuid());
        if (existing)
        {
            await directory.AddUserAsync("alex", null);
        }

        directory.Ldap.DuringBind = () => directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer });
        using var client = directory.Factory.AnonymousClient();
        using (var refused = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alex"), ("password", Password)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        await directory.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            Assert.Equal(existing ? 1 : 0, await db.Users.CountAsync(u => u.Username == "alex", Ct));
            Assert.False(await db.Users.AnyAsync(u => u.Username == "alex" && (u.PasswordHash != null || u.DirectoryObjectId != null), Ct));
            Assert.False(await db.ExternalLogins.AnyAsync(Ct));
            Assert.False(await db.Sessions.AnyAsync(Ct));
            return true;
        });

        directory.Ldap.DuringBind = null;
        await directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings());
        using var works = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alex"), ("password", Password));
        Assert.Equal(HttpStatusCode.OK, works.StatusCode);
    }

    [Fact]
    public async Task The_directory_and_other_providers_change_nobody_while_its_on()
    {
        using var directory = new SigninFixture();
        await directory.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldap.example.com"], BaseDn = "dc=example,dc=com", BindUsername = "reader" });
        directory.Ldap.Accounts["alex"] = Password;
        directory.Ldap.People["alex"] = new LdapPerson("alex@example.com", "Alex", null, DirectoryObjectId: Guid.NewGuid());
        using (var client = directory.Factory.AnonymousClient())
        {
            using var first = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "alex"), ("password", Password));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var link = await directory.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().ExternalLogins.AsNoTracking().SingleAsync(Ct));
        await directory.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, (Guid?)null), Ct));
        var scopes = directory.Factory.Services.GetRequiredService<IServiceScopeFactory>();
        var logger = directory.Factory.Services.GetRequiredService<ILogger<ShipModeTests>>();
        Task<IdentitySnapshot?> SyncAsync() => IdentitySync.ApplyAsync(
            scopes, link.UserId, link.Provider, new IdentityLink(link.Provider, link.Issuer, link.Subject), new IdentityValues { DisplayName = new IdentityValue("New Name") }, logger, Ct);
        var refresh = directory.Factory.Services.GetRequiredService<DirectoryAttributeRefresh>();

        await directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeIdp.Issuer });
        var asked = directory.Ldap.Binds.Count;
        Assert.Equal(new DirectoryAttributeRefreshResult(0), await refresh.BackfillMissingAsync(Ct));
        Assert.Equal(asked, directory.Ldap.Binds.Count);
        await SyncAsync();
        Assert.NotEqual("New Name", (await directory.ReloadAsync(link.UserId)).DisplayName);

        await directory.SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings());
        await refresh.BackfillMissingAsync(Ct);
        Assert.NotEqual(asked, directory.Ldap.Binds.Count);
        await SyncAsync();
        Assert.Equal("New Name", (await directory.ReloadAsync(link.UserId)).DisplayName);
    }

    [Fact]
    public async Task The_commands_go_by_who_ship_lets_in()
    {
        var alex = Ship.Person("alex");
        var robin = Ship.Person("robin");
        var root = await _test.AddUserAsync("root", GroupLevels.Admin, change: u => (u.DirectoryObjectId, u.PasswordHash) = (alex, UserRules.HashPassword(u, Password)));
        var stray = await _test.AddUserAsync("stray", GroupLevels.Admin, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartAsync();
        await LinkAsync(root.Id, alex);

        var list = await CommandAsync("list-admins");
        Assert.Contains("only sign in there", list, StringComparison.Ordinal);
        Assert.Contains("stray", list, StringComparison.Ordinal);
        Assert.Contains("local-account", await RunAsync(Password + Environment.NewLine + Password, "create-admin", "casey"), StringComparison.Ordinal);
        Assert.Contains("only works once that's turned off", await RunAsync(Password, "set-password", "stray"), StringComparison.Ordinal);

        // The directory id still says who root is, so the link comes back by itself.
        Assert.Contains("links it again", await CommandAsync("unlink", "root", OidcPresets.Ship), StringComparison.Ordinal);
        // The link is all that ties stray to anybody, and their HomePort password is no way in now.
        await LinkAsync(stray.Id, robin);
        Assert.Contains("nothing else would tie this account", await CommandAsync("unlink", "stray", OidcPresets.Ship), StringComparison.Ordinal);
        Assert.True(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == stray.Id, Ct)));
        Assert.Contains("has no way to sign in now", await CommandAsync("unlink", "stray", OidcPresets.Ship, "--force"), StringComparison.Ordinal);

        // Taking the directory link away also forgets the directory id, which is what ties root to SHIP.
        await LinkAsync(root.Id, alex, DirectoryIdentity.Provider, "ldap://ldap.example.com");
        Assert.Contains("nothing else would tie this account", await CommandAsync("unlink", "root", DirectoryIdentity.Provider), StringComparison.Ordinal);

        await SetAsync(on: false);
        Assert.DoesNotContain("SHIP", await RunAsync(Password, "set-password", "stray"), StringComparison.Ordinal);
        Assert.DoesNotContain("local-account", await RunAsync(Password + Environment.NewLine + Password, "create-admin", "casey"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Link_oidc_checks_what_the_page_checks_and_says_whose_it_is()
    {
        var alex = Ship.Person("alex");
        var zed = Ship.Person("zed");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.DirectoryObjectId = alex);
        await _test.AddUserAsync("free", GroupLevels.User);
        await StartAsync();
        Task<string> LinkOidcAsync(string account, string subject, string issuer = FakeIdp.Issuer) => CommandAsync("link-oidc", account, OidcPresets.Ship, subject, "--issuer", issuer);

        Assert.Contains($"already belongs to alex (id {user.Id})", await LinkOidcAsync("free", alex.ToString()), StringComparison.Ordinal);
        Assert.Contains("somebody else in SHIP", await LinkOidcAsync("alex", zed.ToString()), StringComparison.Ordinal);
        Assert.Contains($"The SHIP it follows is {FakeIdp.Issuer}", await LinkOidcAsync("free", zed.ToString(), OtherShip), StringComparison.Ordinal);
        Assert.Contains("objectGUID", await LinkOidcAsync("free", "zed"), StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
        Assert.Contains("Linked free", await LinkOidcAsync("free", zed.ToString()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_profile_doesnt_offer_a_name_or_a_password_to_sign_in_with_while_its_on(bool on)
    {
        var id = Ship.Person("alex");
        var alex = await _test.AddUserAsync("alex", GroupLevels.Admin, change: u => (u.DirectoryObjectId, u.PasswordHash) = (id, UserRules.HashPassword(u, Password)));
        await StartAsync();
        using var client = await _test.SignedInClientAsync(alex);
        await SetAsync(on);

        var profile = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);
        Assert.Equal(!on, profile.Contains("a longer name you can sign in with", StringComparison.Ordinal));
        var security = await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct);
        Assert.Equal(!on, security.Contains("to password sign-ins", StringComparison.Ordinal));
        Assert.Equal(on, security.Contains("so set it up in SHIP", StringComparison.Ordinal));
    }

    private static OidcIdentity Identity(Guid id) => new(FakeIdp.Issuer, id.ToString(), "x", null, null, []);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_followed_ship_confirms_setting_up_a_code_while_its_on(bool on)
    {
        var id = Ship.Person("alex");
        var user = await _test.AddUserAsync("alex", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        await StartAsync();
        _test.Idp.Others.Add(OtherShip);
        await _test.ConfigureAsync("keycloak", provider: p => p.DiscoveryUrl = OtherShip + "/.well-known/openid-configuration");
        await LinkAsync(user.Id, id);
        await LinkAsync(user.Id, id, "keycloak", OtherShip);
        await _test.WithDbAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        using var client = await _test.SignedInClientAsync(user);
        await SetAsync(on);
        var session = await _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, session);

        await using var scope = _test.App.Services.CreateAsyncScope();
        var offer = await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct);
        Assert.Equal(!on, offer.Password);
        Assert.Equal(on ? [OidcPresets.Ship] : [OidcPresets.Ship, "keycloak"], offer.Providers.Select(p => p.Id).OrderDescending());

        // A sign-in with another provider from just before it was turned on.
        Confirmed.WithProvider(scope.ServiceProvider, session, user.SecurityStamp, "keycloak", OtherShip, forOwn: true);
        Assert.Equal(!on, (await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)).Confirmed);

        Confirmed.WithProvider(scope.ServiceProvider, session, "another stamp", OidcPresets.Ship, FakeIdp.Issuer, forOwn: true);
        using var body = new StringContent($$"""{"current_password":"{{Password}}"}""", System.Text.Encoding.UTF8, "application/json");
        using var posted = await client.PostAsync(new Uri("/api/v2/2fa/google", UriKind.Relative), body, Ct);
        Assert.Equal(on ? HttpStatusCode.Forbidden : HttpStatusCode.OK, posted.StatusCode);
    }

    private async Task<T> WithHttpAsync<T>(Func<HttpContext, Task<T>> work)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Connection.RemoteIpAddress = IPAddress.Parse(SigninFixture.NewIp());
        return await work(http);
    }

    private async Task<string> TokenAsync(User owner, params string[] scopes)
    {
        var token = ApiTokenRules.Generate();
        await _test.WithDbAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "doors", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        return token;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, string? body = null)
    {
        using var client = _test.Client();
        using var request = AdminApiTests.Request(method, path, token);
        request.Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request, Ct);
    }

    private async Task<string> RunAsync(string typed, params string[] args)
    {
        using var output = new StringWriter();
        using var input = new StringReader(typed);
        await AdminCommands.RunAsync(AdminCommands.Parse(args)!, _test.App.Services, input, output);
        return output.ToString();
    }

    /// <summary>The app's services with a <see cref="ShipSync"/> that can't even open the database.</summary>
    private sealed class BrokenSync(IServiceProvider services) : IServiceProvider, IServiceScopeFactory
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ShipSync)
            ? new ShipSync(this, TimeProvider.System, services.GetRequiredService<IHostApplicationLifetime>(), services.GetRequiredService<ILogger<ShipSync>>())
            : services.GetService(serviceType);

        public IServiceScope CreateScope() => throw new InvalidOperationException("synthetic: the database can't be read");
    }
}
