using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.SelfService;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>Self-registration: off by default, the modes, the group, collisions, email confirmation and limits.</summary>
public sealed class RegistrationTests : IClassFixture<SelfServiceFixture>
{
    private const string Password = "Brand-new-horse-1";

    private readonly SelfServiceFixture _fixture;

    public RegistrationTests(SelfServiceFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Registration_is_off_by_default()
    {
        await _fixture.Factory.UpdateAsync(db => db.Settings.Where(s => s.Name == SelfServiceSettings.Section).ExecuteDeleteAsync(Cancel));
        await _fixture.UseMailAsync();
        await _fixture.Signin.SaveAsync(SigninSettings.Section, new SigninSettings());
        using var client = _fixture.Factory.AnonymousClient();

        Assert.Equal(SelfServiceSettings.RegistrationOff, new SelfServiceSettings().Registration);
        Assert.DoesNotContain(Registration.RegisterPath, await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), AuthSetup.SignInPath), StringComparison.Ordinal);
        var page = await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), Registration.RegisterPath);
        Assert.Contains("You can't create an account here.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Username\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_registration_without_confirmation_creates_an_untrusted_account_in_the_default_group()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        using var client = _fixture.Factory.AnonymousClient();
        Assert.Contains($"href=\"{Registration.RegisterPath}\"", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), AuthSetup.SignInPath), StringComparison.Ordinal);

        var html = await RegisterAsync(client, SigninFixture.NewIp(), "new-person", "new-person@example.test");

        Assert.Contains("Account created", html, StringComparison.Ordinal);
        var user = await FindAsync("new-person");
        Assert.NotNull(user);
        Assert.Equal(GroupLevels.User, user.GroupId);
        Assert.Equal(Registration.AuthSource, user.AuthSource);
        Assert.False(user.IdentifiersTrusted);
        Assert.True(LocalPasswords.Verify(user, Password, out _));
        Assert.Single(await _fixture.AuditAsync(Registration.Action), a => a.UserId == user.Id);
    }

    [Fact]
    public async Task New_accounts_never_join_an_admin_group()
    {
        await UseAsync(new SelfServiceSettings());
        var admin = new CurrentUser(1, "setup-admin", GroupLevels.Admin, null);
        foreach (var group in new[] { GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.Guest })
        {
            var error = await _fixture.Signin.WithScopeAsync(services => SelfServiceAdmin.SaveAsync(services, admin,
                new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationGroupId = group }, null, Confirmed.Done));
            Assert.NotNull(error);
        }

        // Even when Admin is flagged as the default group, registration stays closed rather than make admins.
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        await _fixture.Factory.UpdateAsync(async db =>
        {
            await db.Groups.ExecuteUpdateAsync(g => g.SetProperty(x => x.IsDefault, x => x.Id == GroupLevels.Admin), Cancel);
        });
        try
        {
            using var client = _fixture.Factory.AnonymousClient();
            Assert.Contains("You can't create an account here.", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), Registration.RegisterPath), StringComparison.Ordinal);
            var state = await _fixture.Signin.WithScopeAsync(services => Registration.StateAsync(services, Cancel));
            Assert.False(state.Open);
        }
        finally
        {
            await _fixture.Factory.UpdateAsync(async db =>
            {
                await db.Groups.ExecuteUpdateAsync(g => g.SetProperty(x => x.IsDefault, x => x.Id == GroupLevels.User), Cancel);
            });
        }

        // A chosen ordinary group is used.
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false, RegistrationGroupId = GroupLevels.PowerUser });
        using var other = _fixture.Factory.AnonymousClient();
        await RegisterAsync(other, SigninFixture.NewIp(), "power-joiner", "power-joiner@example.test");
        Assert.Equal(GroupLevels.PowerUser, (await FindAsync("power-joiner"))!.GroupId);
    }

    [Theory]
    [InlineData("taken-name", "fresh-1@example.test", "That user name is taken.")]
    [InlineData("taken@example.test", "fresh-2@example.test", "Choose a user name of 2 to 50")]
    [InlineData("TAKEN-NAME", "fresh-3@example.test", "That user name is taken.")]
    [InlineData("taken-mail", "fresh-4@example.test", "That user name is taken.")]
    [InlineData("dir-linked", "fresh-5@example.test", "That user name is taken.")]
    [InlineData("fresh-name", "taken@example.test", "That email address already has an account.")]
    [InlineData("guest", "fresh-6@example.test", "Choose a user name of 2 to 50")]
    public async Task Names_and_addresses_must_not_collide_with_anyone_elses(string username, string email, string message)
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        if (await FindAsync("taken-name") is null)
        {
            await _fixture.AddUserAsync("taken-name", Password, email: "taken@example.test");
            await _fixture.AddUserAsync("someone", Password, email: "taken-mail");
            var linked = await _fixture.AddUserAsync("dir-person", Password);
            await _fixture.Factory.UpdateAsync(async db =>
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = "ldap://x:389/", Subject = "dir-linked", UserId = linked.Id, Linked = DateTime.UtcNow });
                await db.SaveChangesAsync(Cancel);
            });
        }

        using var client = _fixture.Factory.AnonymousClient();
        var html = await RegisterAsync(client, SigninFixture.NewIp(), username, email);

        Assert.Contains(message, html, StringComparison.Ordinal);
        // Focus opens on the field to change, wherever the first one is.
        var field = message.Contains("email", StringComparison.Ordinal) ? "register-email" : "register-username";
        Assert.Matches($"<input id=\"{field}\"[^>]* aria-describedby=\"register-error[^>]* aria-invalid=\"true\" autofocus", html);
        Assert.Equal(email == "taken@example.test" ? 1 : 0, await CountAsync(email));
    }

    [Fact]
    public async Task Opening_bad_confirmation_links_is_limited_and_audited()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < PasswordRecovery.BadLinksPerAddress; i++)
        {
            Assert.Contains("This link doesn't work", await SelfServiceFixture.GetPageAsync(client, ip, $"{Registration.ConfirmPath}?token=opened-{i}"), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of attempts", await SelfServiceFixture.GetPageAsync(client, ip, $"{Registration.ConfirmPath}?token=opened-x"), StringComparison.Ordinal);
        Assert.Equal(PasswordRecovery.BadLinksPerAddress,
            (await _fixture.AuditAsync(Registration.Action + ".rejected")).Count(a => a.Detail!.Contains("(opened)", StringComparison.Ordinal) && a.Detail.EndsWith($"ip={ip}", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_registration_password_must_match()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationPassword, RegistrationVerifyEmail = false });
        await _fixture.Signin.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(SelfServiceSettings.RegistrationPasswordSecret, "family-only", Cancel);
            return 0;
        });
        using var client = _fixture.Factory.AnonymousClient();

        var wrong = await RegisterAsync(client, SigninFixture.NewIp(), "code-person", "code-person@example.test", "not-it");
        Assert.Contains("That registration password isn't right.", wrong, StringComparison.Ordinal);
        Assert.Null(await FindAsync("code-person"));
        Assert.DoesNotContain(await _fixture.AuditAsync(Registration.Action + ".rejected"), a => a.Detail!.Contains("not-it", StringComparison.Ordinal));

        var right = await RegisterAsync(client, SigninFixture.NewIp(), "code-person", "code-person@example.test", "family-only");
        Assert.Contains("Account created", right, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_registration_password_too_long_to_type_is_refused_on_save()
    {
        var admin = new CurrentUser(1, "setup-admin", GroupLevels.Admin, null);
        var settings = new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationPassword };

        var tooLong = await _fixture.Signin.WithScopeAsync(services =>
            SelfServiceAdmin.SaveAsync(services, admin, settings, new string('x', PasswordSignIn.MaxPasswordLength + 1), Confirmed.Done));
        var longest = await _fixture.Signin.WithScopeAsync(services =>
            SelfServiceAdmin.SaveAsync(services, admin, settings, new string('x', PasswordSignIn.MaxPasswordLength), Confirmed.Done));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, tooLong!.Status);
        Assert.Null(longest);
    }

    [Fact]
    public async Task With_confirmation_nothing_exists_until_the_emailed_link_is_used_once()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen });
        await _fixture.AddUserAsync("has-account", Password, email: "has-account@example.test");
        using var client = _fixture.Factory.AnonymousClient();

        var pending = await RegisterAsync(client, SigninFixture.NewIp(), "confirm-me", "confirm-me@example.test");
        var existing = await RegisterAsync(client, SigninFixture.NewIp(), "another-name", "has-account@example.test");

        Assert.Contains("Check your email", pending, StringComparison.Ordinal);
        Assert.Equal(
            SelfServiceFixture.Card(pending).Replace("confirm-me@example.test", "X", StringComparison.Ordinal),
            SelfServiceFixture.Card(existing).Replace("has-account@example.test", "X", StringComparison.Ordinal));
        Assert.Null(await FindAsync("confirm-me"));
        Assert.Contains("already has one", (await _fixture.Smtp.WaitForAsync(m => m.To == "has-account@example.test")).Body, StringComparison.Ordinal);

        var token = SelfServiceFixture.TokenIn((await _fixture.Smtp.WaitForAsync(m => m.To == "confirm-me@example.test")).Body);
        var row = await _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AccountTokens.AsNoTracking().SingleAsync(t => t.Username == "confirm-me", Cancel));
        Assert.Equal(AccountTokens.Hash(token), row.TokenHash);
        Assert.DoesNotContain(Password, row.PasswordHash, StringComparison.Ordinal);

        var path = $"{Registration.ConfirmPath}?token={token}";
        Assert.Contains("confirm-me", await SelfServiceFixture.GetPageAsync(client, SigninFixture.NewIp(), path), StringComparison.Ordinal);
        Assert.Null(await FindAsync("confirm-me"));

        var ip = SigninFixture.NewIp();
        var created = await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(client, ip, path, "confirm", [("Token", token)]));
        Assert.Contains("Account created", created, StringComparison.Ordinal);
        var user = await FindAsync("confirm-me");
        Assert.NotNull(user);
        Assert.True(LocalPasswords.Verify(user, Password, out _));

        var again = await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(client, ip, path, "confirm", [("Token", token)], formPage: Registration.RegisterPath));
        Assert.Contains("This link doesn't work", again, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attempts_are_limited_per_address()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        for (var i = 0; i < Registration.AttemptsPerAddress; i++)
        {
            Assert.DoesNotContain("a lot of attempts", await RegisterAsync(client, ip, "x", $"limit-{i}@example.test"), StringComparison.Ordinal);
        }

        Assert.Contains("That's a lot of attempts", await RegisterAsync(client, ip, "limit-person", "limit-person@example.test"), StringComparison.Ordinal);
        Assert.Null(await FindAsync("limit-person"));
    }

    [Fact]
    public async Task A_directory_sign_in_never_takes_over_a_self_registered_account()
    {
        await UseAsync(new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        using var client = _fixture.Factory.AnonymousClient();
        await RegisterAsync(client, SigninFixture.NewIp(), "colleague", "squatter@example.test");
        await _fixture.Signin.SaveAsync(LdapSettings.Section,
            new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldap://directory.example.test"], BaseDn = "dc=example,dc=test" });
        _fixture.Signin.Ldap.Accounts["colleague"] = "Directory-pass-1";
        try
        {
            using var login = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "colleague"), ("password", "Directory-pass-1"));

            Assert.NotEqual(HttpStatusCode.OK, login.StatusCode);
            var user = await FindAsync("colleague");
            Assert.True(LocalPasswords.Verify(user!, Password, out _));
            Assert.Contains(await _fixture.AuditAsync("signin.directory-refused"), a => a.UserId == user!.Id);
        }
        finally
        {
            _fixture.Signin.Ldap.Accounts.Remove("colleague");
            await _fixture.Signin.SaveAsync(LdapSettings.Section, new LdapSettings());
        }
    }

    private async Task UseAsync(SelfServiceSettings settings)
    {
        await _fixture.UseMailAsync();
        await _fixture.UseSelfServiceAsync(settings);
        await _fixture.Signin.SaveAsync(SigninSettings.Section, new SigninSettings());
        await _fixture.Signin.SaveAsync(LdapSettings.Section, new LdapSettings());
    }

    private static async Task<string> RegisterAsync(HttpClient client, string ip, string username, string email, string? registrationPassword = null)
    {
        (string, string)[] fields = [("Username", username), ("Email", email), ("Password", Password), ("Confirm", Password), ("RegistrationPassword", registrationPassword ?? string.Empty)];
        return await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(client, ip, Registration.RegisterPath, "register", fields));
    }

    private Task<User?> FindAsync(string username) =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == username, Cancel));

    private Task<int> CountAsync(string email) =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.CountAsync(u => u.Email == email || u.Username == email, Cancel));
}
