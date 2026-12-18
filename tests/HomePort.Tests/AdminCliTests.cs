using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The <c>admin</c> command: <c>dotnet HomePort.Web.dll admin &lt;command&gt;</c>.</summary>
public sealed class AdminCliTests : IDisposable
{
    private const string DirectoryHost = "ldap://dc.example.test";

    private readonly FakeLdapGateway _ldap = new();
    private readonly HomePortFactory _factory;

    public AdminCliTests() => _factory = new HomePortFactory { ConfigureServices = services => services.AddSingleton<LdapGateway>(_ldap) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Other_arguments_are_left_to_the_web_host_and_bad_ones_print_the_usage()
    {
        Assert.Null(await AdminCli.TryRunAsync(["import", "--db", "a.db"]));
        Assert.Null(await AdminCli.TryRunAsync([]));

        using var output = new StringWriter();
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin"], TextReader.Null, output));
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "delete-everything"], TextReader.Null, output));
        // A password is never an argument: it would end up in the shell history and the process list.
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "set-password", "root", "Secret-pass-1"], TextReader.Null, output));
        Assert.Contains("set-password <user>", output.ToString(), StringComparison.Ordinal);

        using var linkOutput = new StringWriter();
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "link-oidc", "root"], TextReader.Null, linkOutput));
        Assert.Contains("Object ID", linkOutput.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Set_password_reads_standard_input_and_signs_the_account_out_everywhere()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin, authSource: OrganizrImport.ImportedAuthSource);
        await AddSessionAsync(root.Id);

        var (code, output) = await RunAsync("New-pass-word-1\n", "set-password", "ROOT");

        Assert.Equal(0, code);
        Assert.DoesNotContain("New-pass-word-1", output, StringComparison.Ordinal);
        var stored = await UserAsync(root.Id);
        Assert.True(LocalPasswords.Verify(stored, "New-pass-word-1", out _));
        Assert.NotEqual(root.SecurityStamp, stored.SecurityStamp);
        Assert.Equal(OrganizrImport.ImportedAuthSource, stored.AuthSource);
        await _factory.UpdateAsync(async db => Assert.All(await db.Sessions.Where(s => s.UserId == root.Id).ToListAsync(Ct), s => Assert.True(s.Revoked)));
        var audit = await LastAuditAsync();
        Assert.Equal(("user.password-reset", "command line", (int?)null), (audit.Action, audit.Username, audit.UserId));

        // And the account signs in with it.
        using var signIn = await SigninFixture.CompatLoginAsync(_factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "root"), ("password", "New-pass-word-1"));
        Assert.Equal(System.Net.HttpStatusCode.OK, signIn.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short\n")]
    public async Task A_missing_or_short_password_changes_nothing(string input)
    {
        var root = await AddUserAsync("root", GroupLevels.Admin);

        var (code, _) = await RunAsync(input, "set-password", "root");

        Assert.Equal(1, code);
        Assert.Null((await UserAsync(root.Id)).PasswordHash);
        var audit = await LastAuditAsync();
        Assert.Equal("admin-cli.refused", audit.Action);
        Assert.DoesNotContain("short", audit.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("set-password", "nobody")]
    [InlineData("reset-2fa", "nobody")]
    [InlineData("link-ldap", "nobody")]
    [InlineData("link-oidc", "nobody", "keycloak", "sub-1")]
    [InlineData("unlink", "nobody", "keycloak")]
    public async Task Unknown_users_are_refused_and_recorded(params string[] args)
    {
        var (code, output) = await RunAsync("Some-pass-word-1\n", args);

        Assert.Equal(1, code);
        Assert.Equal("There's no account named 'nobody'.", output.Trim());
        var audit = await LastAuditAsync();
        Assert.Equal(("admin-cli.refused", $"{args[0]} nobody: There's no account named 'nobody'."), (audit.Action, audit.Detail));
        await _factory.UpdateAsync(async db => Assert.Empty(await db.ExternalLogins.ToListAsync(Ct)));
    }

    [Fact]
    public async Task Reset_2fa_turns_two_factor_sign_in_off()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin);
        await WithScopeAsync(services => services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(root.Id), "FAKETOTPSECRET", Ct));

        var (code, _) = await RunAsync(string.Empty, "reset-2fa", "root");

        Assert.Equal(0, code);
        Assert.False(await WithScopeAsync(services => services.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(root.Id), Ct)));
        var audit = await LastAuditAsync();
        Assert.Equal(("user.2fa.reset", "command line"), (audit.Action, audit.Username));
    }

    [Fact]
    public async Task Link_ldap_lets_an_imported_admin_in_with_their_directory_password()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin, authSource: OrganizrImport.ImportedAuthSource);
        Assert.Equal(1, (await RunAsync(string.Empty, "link-ldap", "root")).Code);

        await SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = [DirectoryHost], UserSuffix = "@example.test" });
        _ldap.Accounts["root@example.test"] = "Dir-pass-1";
        using (var before = await LoginAsync("root", "Dir-pass-1"))
        {
            // Without its directory link the directory never reaches an Admin account.
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, before.StatusCode);
        }

        var (code, output) = await RunAsync(string.Empty, "link-ldap", "root");

        Assert.Equal(0, code);
        Assert.Contains("is a directory account now", output, StringComparison.Ordinal);
        var stored = await UserAsync(root.Id);
        Assert.Equal(DirectoryIdentity.Provider, stored.AuthSource);
        using (var after = await LoginAsync("root", "Dir-pass-1"))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, after.StatusCode);
        }

        Assert.Contains("user.directory-link", await AuditActionsAsync());
    }

    [Fact]
    public async Task Link_oidc_uses_the_issuer_from_the_discovery_url_and_refuses_identities_linked_elsewhere()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin);
        var other = await AddUserAsync("other", GroupLevels.User);
        await SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { DiscoveryUrl = "https://idp.example.test/realms/home/.well-known/openid-configuration" });

        var (code, output) = await RunAsync(string.Empty, "link-oidc", "root", "Keycloak", "sub-root");

        Assert.Equal(0, code);
        Assert.Contains("isn't switched on yet", output, StringComparison.Ordinal);
        await _factory.UpdateAsync(async db =>
        {
            var link = await db.ExternalLogins.SingleAsync(Ct);
            Assert.Equal(("keycloak", "https://idp.example.test/realms/home", "sub-root", root.Id), (link.Provider, link.Issuer, link.Subject, link.UserId));
        });
        Assert.Equal("user.sso-link", (await LastAuditAsync()).Action);

        Assert.Equal(1, (await RunAsync(string.Empty, "link-oidc", "other", "keycloak", "sub-root")).Code);
        Assert.Equal(1, (await RunAsync(string.Empty, "link-oidc", "root", "keycloak", "sub-another")).Code);
        Assert.Equal(1, (await RunAsync(string.Empty, "link-oidc", "other", "nonsense", "sub-other")).Code);
        await _factory.UpdateAsync(async db => Assert.Equal(1, await db.ExternalLogins.CountAsync(Ct)));
        Assert.Equal(0, (await RunAsync(string.Empty, "link-oidc", "other", "keycloak", "sub-other", "--issuer", "https://other.example.test")).Code);
        await _factory.UpdateAsync(async db => Assert.Equal("https://other.example.test", (await db.ExternalLogins.SingleAsync(l => l.UserId == other.Id, Ct)).Issuer));
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555", "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0")]
    [InlineData("contoso.onmicrosoft.com", null)]
    public void Entra_issuers_need_the_tenant_id(string tenant, string? issuer)
    {
        var entra = OidcPresets.Find("entra")!;

        Assert.Equal(issuer, AdminCommands.IssuerFor(entra, new OidcProviderSettings { TenantId = tenant }));
    }

    [Fact]
    public async Task Unlink_keeps_the_last_way_in_unless_forced_and_never_touches_the_import_record()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin);
        await SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true });
        await SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { Enabled = true });
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://idp.example.test", Subject = "sub-root", UserId = root.Id, Linked = DateTime.UtcNow });
            db.ExternalLogins.Add(new ExternalLogin { Provider = OrganizrImport.ImportProvenanceProvider, Issuer = "uuid", Subject = "1", UserId = root.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal(1, (await RunAsync(string.Empty, "unlink", "root", "keycloak")).Code);
        Assert.Equal(1, (await RunAsync(string.Empty, "unlink", "root", OrganizrImport.ImportProvenanceProvider, "--force")).Code);
        Assert.Equal(1, (await RunAsync(string.Empty, "unlink", "root", "synology")).Code);
        await _factory.UpdateAsync(async db => Assert.Equal(2, await db.ExternalLogins.CountAsync(Ct)));

        var (code, output) = await RunAsync(string.Empty, "unlink", "root", "keycloak", "--force");

        Assert.Equal(0, code);
        Assert.Contains("has no way to sign in now", output, StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.Equal(OrganizrImport.ImportProvenanceProvider, (await db.ExternalLogins.SingleAsync(Ct)).Provider));
        Assert.Equal("user.links-removed", (await LastAuditAsync()).Action);
    }

    [Fact]
    public async Task List_admins_says_who_can_sign_in()
    {
        await AddUserAsync("root", GroupLevels.Admin, passwordHash: "$2y$10$abcdefghijklmnopqrstuvABCDEFGHIJKLMNOPQRSTUVWXYZ01234");
        await AddUserAsync("co", GroupLevels.CoAdmin, disabled: true);
        await AddUserAsync("someone", GroupLevels.User);

        var (code, output) = await RunAsync(string.Empty, "list-admins");

        Assert.Equal(0, code);
        Assert.Contains("root (id ", output, StringComparison.Ordinal);
        Assert.Contains("Admin): from local, password yes, two-factor no, links none, can sign in yes", output, StringComparison.Ordinal);
        Assert.Contains("Co-Admin, disabled): ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("someone", output, StringComparison.Ordinal);
        Assert.DoesNotContain("$2y$", output, StringComparison.Ordinal);
        Assert.Equal("admin-cli.list-admins", (await LastAuditAsync()).Action);
    }

    [Fact]
    public async Task List_admins_warns_when_no_admin_can_sign_in()
    {
        await AddUserAsync("root", GroupLevels.Admin);

        var (_, output) = await RunAsync(string.Empty, "list-admins");

        Assert.Contains("No Admin can sign in right now", output, StringComparison.Ordinal);
    }

    private async Task<(int Code, string Output)> RunAsync(string input, params string[] args)
    {
        var command = AdminCommands.Parse(args) ?? throw new InvalidOperationException("Not a command: " + string.Join(' ', args));
        using var reader = new StringReader(input);
        using var writer = new StringWriter();
        var code = await AdminCommands.RunAsync(command, _factory.Services, reader, writer);
        return (code, writer.ToString());
    }

    private async Task<User> AddUserAsync(string username, int groupId, string authSource = "local", string? passwordHash = null, bool disabled = false)
    {
        var user = new User { Username = username, GroupId = groupId, Created = DateTime.UtcNow, AuthSource = authSource, PasswordHash = passwordHash, Disabled = disabled };
        await _factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    private Task AddSessionAsync(int userId) => _factory.UpdateAsync(async db =>
    {
        db.Sessions.Add(new Session { Id = Guid.NewGuid().ToString("N"), UserId = userId, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1) });
        await db.SaveChangesAsync(Ct);
    });

    private async Task<User> UserAsync(int id)
    {
        User user = null!;
        await _factory.UpdateAsync(async db => user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct));
        return user;
    }

    private async Task<AuditEntry> LastAuditAsync()
    {
        AuditEntry entry = null!;
        await _factory.UpdateAsync(async db => entry = await db.AuditLog.AsNoTracking().OrderBy(a => a.Id).LastAsync(Ct));
        return entry;
    }

    private async Task<List<string>> AuditActionsAsync()
    {
        List<string> actions = [];
        await _factory.UpdateAsync(async db => actions = await db.AuditLog.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct));
        return actions;
    }

    private Task<HttpResponseMessage> LoginAsync(string username, string password) =>
        SigninFixture.CompatLoginAsync(_factory.AnonymousClient(), SigninFixture.NewIp(), ("username", username), ("password", password));

    private async Task SaveAsync<T>(string section, T value)
        where T : class => await WithScopeAsync(services => services.GetRequiredService<SettingsStore>().SaveAsync(section, value, Ct));

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private async Task WithScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }
}

/// <summary>The command as the container runs it: its own host on the data folder from <c>HomePort__DataPath</c>.</summary>
[Collection(nameof(ProcessWideState))]
public sealed class AdminCliHostTests
{
    [Fact]
    public async Task It_runs_against_the_data_folder_without_the_web_server()
    {
        using var data = new TempDirectory();
        using var output = new StringWriter();
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        int? exitCode;
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            exitCode = await AdminCli.TryRunAsync(["admin", "list-admins"], TextReader.Null, output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Equal(0, exitCode);
        Assert.Contains("No Admin can sign in right now", output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName)));
    }
}
