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
public sealed class ShipModeTests : IDisposable
{
    private const string Password = "Correct-horse-1";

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
            var error = await Assert.ThrowsAsync<OidcSignInException>(() => ShipAccountSignIn.FindAsync(scope.ServiceProvider, db, "keycloak", identity, DateTime.UtcNow, Ct));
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
        Assert.Equal(ShipMode.BlockedInShip, await UserFormSave.UpdateAsync(db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), caller, blocked.Id, enable, _test.Time, Ct));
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

    private async Task StartAsync()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        await SetAsync(on: true);
        Assert.True(await _test.App.Services.GetRequiredService<ShipSync>().ReadAsync(TimeSpan.Zero, Ct));
    }

    private Task<bool> SetAsync(bool on) => _test.WithDbAsync(async db =>
    {
        await new SettingsStore(db, _test.Time).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = on, Issuer = FakeIdp.Issuer }, Ct);
        return true;
    });

    // Who got a session, or null.
    private async Task<int?> SignInAsync(Guid id, string username, string? email = null)
    {
        _test.Idp.Claims = FakeIdp.Person(id.ToString(), username, email);
        _test.SignIns.Clear();
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, OidcPresets.Ship);
        return _test.SignIns.SingleOrDefault()?.User.Id;
    }

    private Task<User> UserAsync(int id) => _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));
}
