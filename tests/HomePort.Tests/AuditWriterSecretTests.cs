using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests;

/// <summary>Drives a representative set of audit writers with synthetic secrets and checks none of them reach the log.</summary>
public sealed class AuditWriterSecretTests : IClassFixture<SigninFixture>
{
    private const string LocalPassword = "Local-pass-7Q9zX2";
    private const string WrongPassword = "Wrong-pass-4K8mV1";
    private const string PasswordTypedAsName = "Typed-in-name-box-3J6n";
    private const string DirectoryPassword = "Directory-pass-5R2w";
    private const string NewUserPassword = "New-user-pass-8T1y";
    private const string ChangedPassword = "Changed-pass-6U3p";

    private readonly SigninFixture _fixture;

    public AuditWriterSecretTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Writers_never_store_secret_looking_values()
    {
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" });
        _fixture.Ldap.Accounts["dirnewbie@corp.test"] = DirectoryPassword;
        await _fixture.AddUserAsync("auditee", LocalPassword);
        using var anonymous = _fixture.Factory.AnonymousClient();

        (await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", "auditee"), ("password", WrongPassword))).Dispose();
        (await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", PasswordTypedAsName), ("password", WrongPassword))).Dispose();
        (await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", "auditee"), ("password", LocalPassword))).Dispose();
        (await SigninFixture.CompatLoginAsync(anonymous, SigninFixture.NewIp(), ("username", "dirnewbie"), ("password", DirectoryPassword))).Dispose();

        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.AddUserAsync("auditadmin", null, GroupLevels.Admin));
        (await PostAsync(admin, "/api/v2/users", new { username = "made", password = NewUserPassword, email = "made@example.test" })).AssertSuccess("User created");
        var made = await _fixture.Factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == "made", Cancel));
        (await PutAsync(admin, $"/api/v2/users/{made.Id}", new { password = ChangedPassword })).AssertSuccess("User info updated");

        using var importInstance = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await using (var scope = importInstance.Services.CreateAsyncScope())
        {
            await ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider)
                .ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, importInstance.DataPath, null, Cancel);
        }

        var entries = await _fixture.Factory.QueryAsync(db => db.AuditLog.ToListAsync(Cancel));
        entries.AddRange(await importInstance.QueryAsync(db => db.AuditLog.ToListAsync(Cancel)));
        string[] secrets =
        [
            LocalPassword, WrongPassword, PasswordTypedAsName, DirectoryPassword, NewUserPassword, ChangedPassword,
            OrganizrFixture.BindPassword, OrganizrFixture.ImportedToken, OrganizrFixture.BcryptHash,
            "fake-entra-secret", "fakeapikey0000000000", "fake-plex-server-token", "fake-user-plex-token", "FAKETOTPSECRET",
        ];

        foreach (var action in new[] { "signin.failed", "signin.ok", "user.create", "user.update", "import.organizr" })
        {
            Assert.Contains(entries, e => e.Action == action);
        }

        Assert.All(entries, entry =>
        {
            Assert.False(AuditRedaction.LooksSecret(entry.Detail), $"{entry.Action}: {entry.Detail}");
            Assert.False(AuditRedaction.LooksSecret(entry.Username), $"{entry.Action}: {entry.Username}");
            foreach (var secret in secrets)
            {
                Assert.DoesNotContain(secret, $"{entry.Username} {entry.Action} {entry.Detail}", StringComparison.OrdinalIgnoreCase);
            }
        });
    }
}
