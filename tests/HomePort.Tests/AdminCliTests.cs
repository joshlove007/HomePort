using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users;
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
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://id.example.test", Subject = "root", UserId = root.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        var (code, output) = await RunAsync("New-pass-word-1\n", "set-password", "ROOT");

        Assert.Equal(0, code);
        Assert.Contains("Keycloak can still sign in to this account. If one isn't theirs, remove it with 'admin unlink <user> <provider>' (keycloak).", output, StringComparison.Ordinal);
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

    [Fact]
    public async Task Local_account_is_made_and_set_up_again_and_keeps_its_second_step()
    {
        var (code, output) = await RunAsync("New-pass-word-1\n", "local-account", "rescue");

        Assert.Equal(0, code);
        Assert.DoesNotContain("New-pass-word-1", output, StringComparison.Ordinal);
        Assert.Contains("/signin/local", output, StringComparison.Ordinal);
        var made = await _factory.Services.CreateScope().ServiceProvider.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.IsLocalAccount, Ct);
        Assert.Equal(("rescue", GroupLevels.Admin), (made.Username, made.GroupId));
        Assert.NotNull(made.TotpRecoveryCodes);

        Assert.Equal(1, (await RunAsync(string.Empty, "reset-2fa", "rescue")).Code);
        Assert.Equal(1, (await RunAsync("New-pass-word-1\n", "local-account", "second")).Code);
        Assert.Equal(1, (await RunAsync("short\n", "local-account", "rescue")).Code);
        Assert.Equal(0, (await RunAsync("Newer-pass-word-2\n", "local-account", "rescue")).Code);
        Assert.True(LocalPasswords.Verify(await UserAsync(made.Id), "Newer-pass-word-2", out _));
        Assert.Contains("only at /signin/local", (await RunAsync(string.Empty, "list-admins")).Output, StringComparison.Ordinal);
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
    public async Task Make_local_clears_a_directory_origin_even_without_a_link()
    {
        var root = await AddUserAsync("root", GroupLevels.Admin, authSource: DirectoryIdentity.Provider);
        Assert.Equal(0, (await RunAsync("Local-pass-1\n", "set-password", "root")).Code);

        var (code, output) = await RunAsync(string.Empty, "make-local", "root");

        Assert.Equal(0, code);
        Assert.Contains("directory sign-in is off", output, StringComparison.Ordinal);
        var stored = await UserAsync(root.Id);
        Assert.True(stored.DirectorySignInDisabled);
        Assert.Equal(UserRules.LocalSource, stored.AuthSource);
        Assert.Contains("user.directory-unlink", await AuditActionsAsync());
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

        Assert.Contains("No Admin can sign in right now. Use create-admin or set-password", output, StringComparison.Ordinal);
        // The directory isn't used for sign-in, so linking to it wouldn't help.
        Assert.DoesNotContain("link-ldap", output, StringComparison.Ordinal);

        await SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = [DirectoryHost] });
        Assert.Contains("Use create-admin, set-password or link-ldap", (await RunAsync(string.Empty, "list-admins")).Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("root", "root")]
    [InlineData("alice@example.test", "alice@example.test")]
    [InlineData("Jo Ann", "'Jo Ann'")]
    [InlineData("o'brien", @"'o'\''brien'")]
    [InlineData("$(reboot)", "'$(reboot)'")]
    // A command with the control characters replaced could name a different account, so there's none.
    [InlineData("ro\u001b[2Jot", null)]
    [InlineData("ro?ot", "'ro?ot'")]
    public void Printed_commands_quote_user_names_for_the_shell(string username, string? quoted) =>
        Assert.Equal(quoted, AdminCommands.Quote(username));

    [Fact]
    public async Task Unlink_refusal_suggests_ways_in_that_work_with_the_names_quoted()
    {
        var jo = await AddUserAsync("Jo Ann", GroupLevels.Admin);
        await SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true });
        await SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { Enabled = true });
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://idp.example.test", Subject = "sub-jo", UserId = jo.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        var (code, output) = await RunAsync(string.Empty, "unlink", "Jo Ann", "keycloak");

        Assert.Equal(1, code);
        Assert.Contains("(admin set-password 'Jo Ann')", output, StringComparison.Ordinal);
        Assert.Contains("admin reset-2fa 'Jo Ann'", output, StringComparison.Ordinal);
        Assert.Contains("check that its other sign-in method still works", output, StringComparison.Ordinal);
        Assert.DoesNotContain("link-ldap", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_command_is_suggested_for_a_name_with_control_characters()
    {
        // Imported names aren't checked like create-admin's; "ro?ot" is another account the command could hit.
        var odd = await AddUserAsync("ro\u001bot", GroupLevels.Admin);
        await AddUserAsync("ro?ot", GroupLevels.Admin);
        await SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true });
        await SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { Enabled = true });
        await _factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://idp.example.test", Subject = "sub-odd", UserId = odd.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        var (code, output) = await RunAsync(string.Empty, "unlink", "ro\u001bot", "keycloak");
        var (_, relink) = await RunAsync(string.Empty, "link-oidc", "ro\u001bot", "keycloak", "sub-other", "--issuer", "https://idp.example.test");

        Assert.Equal(1, code);
        Assert.Contains("That's ro?ot's last way to sign in", output, StringComparison.Ordinal);
        Assert.Contains(AdminCommands.NameNeedsRenaming, output, StringComparison.Ordinal);
        Assert.Contains(AdminCommands.NameNeedsRenaming, relink, StringComparison.Ordinal);
        Assert.DoesNotContain("admin ", output + relink, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', output + relink);
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true, true)]
    [InlineData(GroupLevels.Admin, false, false)]
    [InlineData(GroupLevels.User, true, false)]
    public async Task Link_oidc_warns_when_signing_in_can_demote_the_account(int groupId, bool updateGroups, bool warns)
    {
        await AddUserAsync("root", groupId);
        await SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true, UpdateGroupsOnLogin = updateGroups });
        await SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings { Enabled = true });

        var (code, output) = await RunAsync(string.Empty, "link-oidc", "root", "keycloak", "sub-root", "--issuer", "https://idp.example.test");
        // Linking the same identity again succeeds too, and warns the same way.
        var (againCode, again) = await RunAsync(string.Empty, "link-oidc", "root", "keycloak", "sub-root", "--issuer", "https://idp.example.test");

        const string warning = "Keycloak updates groups at every sign-in, so signing in with it can move root out of the Admin group";
        Assert.Equal((0, 0), (code, againCode));
        Assert.Contains("already linked to that Keycloak identity", again, StringComparison.Ordinal);
        Assert.Equal(warns, output.Contains(warning, StringComparison.Ordinal));
        Assert.Equal(warns, again.Contains(warning, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_admin_makes_a_first_admin_who_can_sign_in()
    {
        // A setup token HomePort wrote at startup, as there was no Admin.
        _ = _factory.Services;
        var tokenFile = Path.Combine(_factory.DataPath, "setup-token");
        await File.WriteAllTextAsync(tokenFile, "hps_made-at-startup", Ct);

        var (code, output) = await RunAsync("First-admin-pass-1\n", "create-admin", "root", "--email", "root@example.test");

        Assert.Equal(0, code);
        // The token is dead now, so its file goes too.
        Assert.False(File.Exists(tokenFile));
        Assert.Contains("Created the Admin account root", output, StringComparison.Ordinal);
        Assert.Contains("Next steps:", output, StringComparison.Ordinal);
        Assert.Contains("Moving from Organizr? Its import leaves this account as it is", output, StringComparison.Ordinal);
        // The password form, even with single sign-on set to redirect automatically.
        Assert.Contains("/signin?local=1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("already", output, StringComparison.Ordinal);
        Assert.DoesNotContain("First-admin-pass-1", output, StringComparison.Ordinal);
        User root = null!;
        await _factory.UpdateAsync(async db => root = await db.Users.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(("root", "root@example.test", GroupLevels.Admin, UserRules.LocalSource), (root.Username, root.Email, root.GroupId, root.AuthSource));
        Assert.True(LocalPasswords.Verify(root, "First-admin-pass-1", out _));
        var audit = await LastAuditAsync();
        Assert.Equal(("user.create", "command line"), (audit.Action, audit.Username));
        Assert.DoesNotContain("First-admin-pass-1", audit.Detail, StringComparison.Ordinal);

        using var signIn = await LoginAsync("root", "First-admin-pass-1");
        Assert.Equal(System.Net.HttpStatusCode.OK, signIn.StatusCode);
        Assert.Contains("can sign in yes", (await RunAsync(string.Empty, "list-admins")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_admin_still_works_when_admins_exist_but_says_so()
    {
        await AddUserAsync("old-root", GroupLevels.Admin);

        var (code, output) = await RunAsync("Rescue-pass-1\n", "create-admin", "rescue");

        Assert.Equal(0, code);
        Assert.Contains("there was already an Admin (old-root)", output, StringComparison.Ordinal);
        Assert.Contains("then sign in as that Admin and delete or disable this one", output, StringComparison.Ordinal);
        Assert.Contains("while other Admins exist", (await LastAuditAsync()).Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ROOT", null, "Good-pass-word-1\n")]
    [InlineData("new-name", "root@example.test", "Good-pass-word-1\n")]
    [InlineData("root@example.test", null, "Good-pass-word-1\n")]
    [InlineData("new-name", null, "short\n")]
    [InlineData("new-name", null, "")]
    [InlineData("new-name", "not an email", "Good-pass-word-1\n")]
    [InlineData("new name!", null, "Good-pass-word-1\n")]
    public async Task Create_admin_refuses_taken_names_and_bad_input_and_creates_nothing(string username, string? email, string input)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Username = "root", Email = "root@example.test", GroupId = GroupLevels.User, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        var (code, _) = await RunAsync(input, email is null ? ["create-admin", username] : ["create-admin", username, "--email", email]);

        Assert.Equal(1, code);
        await _factory.UpdateAsync(async db => Assert.Equal(1, await db.Users.CountAsync(Ct)));
        Assert.Equal("admin-cli.refused", (await LastAuditAsync()).Action);
    }

    [Fact]
    public async Task Create_admin_never_takes_the_password_as_an_argument()
    {
        using var output = new StringWriter();

        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "create-admin", "root", "Secret-pass-1"], TextReader.Null, output));
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "create-admin", "root", "--password", "Secret-pass-1"], TextReader.Null, output));
        Assert.Contains("create-admin <user> [--email <email>]", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ro\not", null)]
    [InlineData("root\r", null)]
    [InlineData("ro\u0007ot", null)]
    [InlineData("root", "root@example.test\n")]
    public async Task Create_admin_refuses_control_characters_before_asking_for_a_password(string username, string? email)
    {
        using var output = new StringWriter();
        string[] args = email is null ? ["create-admin", username] : ["create-admin", username, "--email", email];

        var code = await AdminCommands.RunAsync(AdminCommands.Parse(args)!, _factory.Services, new UnreadableInput(), output);

        Assert.Equal(1, code);
        Assert.Contains("control characters", output.ToString(), StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Ct)));
        var audit = await LastAuditAsync();
        Assert.Equal("admin-cli.refused", audit.Action);
        Assert.DoesNotContain(audit.Detail!, char.IsControl);
    }

    [Fact]
    public async Task Create_admin_in_directory_only_mode_points_at_linking_instead_of_the_password()
    {
        await SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = [DirectoryHost] });

        var (code, output) = await RunAsync("Good-pass-word-1\n", "create-admin", "root");

        Assert.Equal(0, code);
        Assert.Contains("this password can't be used", output, StringComparison.Ordinal);
        Assert.Contains("admin link-ldap root", output, StringComparison.Ordinal);
        Assert.Contains("admin link-oidc root", output, StringComparison.Ordinal);
        Assert.Contains("updates groups at every sign-in", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign in at", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_admin_suggests_the_directory_only_while_sign_in_uses_it()
    {
        // Directory only, but the directory is switched off: linking to it wouldn't get anyone in.
        await SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = false, Mode = LdapSettings.External, Hosts = [DirectoryHost] });

        var (code, output) = await RunAsync("Good-pass-word-1\n", "create-admin", "root");

        Assert.Equal(0, code);
        Assert.Contains("this password can't be used", output, StringComparison.Ordinal);
        Assert.DoesNotContain("link-ldap", output, StringComparison.Ordinal);
        Assert.Contains("admin link-oidc root", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_admin_doesnt_take_an_option_for_the_user_name()
    {
        using var output = new StringWriter();

        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "create-admin", "--email", "root@example.test"], TextReader.Null, output));
        Assert.Equal(2, await AdminCli.TryRunAsync(["admin", "create-admin", "-root"], TextReader.Null, output));
        Assert.Contains("create-admin <user> [--email <email>]", output.ToString(), StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(Ct)));
    }

    [Fact]
    public async Task Create_admin_takes_an_email_that_starts_with_a_dash_but_no_option_as_the_email()
    {
        Assert.Equal("-root@example.test", AdminCommands.Parse(["create-admin", "root", "--email", "-root@example.test"])?.Email);
        Assert.Null(AdminCommands.Parse(["create-admin", "root", "--email", "--password"]));

        var (code, _) = await RunAsync("Good-pass-word-1\n", "create-admin", "root", "--email", "-root@example.test");

        Assert.Equal(0, code);
        await _factory.UpdateAsync(async db => Assert.Equal("-root@example.test", (await db.Users.SingleAsync(Ct)).Email));
    }

    [Fact]
    public async Task Create_admin_prints_the_other_admins_names_without_control_characters()
    {
        await AddUserAsync("old\u001b[31mroot\nFAKE LINE", GroupLevels.Admin);

        var (code, output) = await RunAsync("Rescue-pass-1\n", "create-admin", "rescue");

        Assert.Equal(0, code);
        Assert.Contains("(old?[31mroot?FAKE LINE)", output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', output);
    }

    [Theory]
    [InlineData("https://portal.example.test", "https://portal.example.test/signin?local=1")]
    [InlineData("https://portal.example.test/home/", "https://portal.example.test/home/signin?local=1")]
    [InlineData(" https://portal.example.test/home?tab=1#top ", "https://portal.example.test/home/signin?local=1")]
    [InlineData("", "/signin?local=1 on HomePort")]
    [InlineData("portal.example.test", "/signin?local=1 on HomePort")]
    public void Create_admin_builds_the_sign_in_link_from_the_public_url_path(string publicUrl, string expected) =>
        Assert.Equal(expected, AdminCommands.SignInLink(publicUrl));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_admin_refuses_and_records_a_name_taken_while_the_password_was_typed(bool asEmail)
    {
        // Someone else takes the email, as a user name or (the email index isn't unique) as their own email, between the
        // first check and the save.
        using var input = new InputThen(
            async () => await _factory.UpdateAsync(async db =>
            {
                db.Users.Add(new User { Username = asEmail ? "someone" : "root@example.test", Email = asEmail ? "root@example.test" : null, Created = DateTime.UtcNow });
                await db.SaveChangesAsync(Ct);
            }),
            "Good-pass-word-1");

        var (code, output) = await RunAsync(input, "create-admin", "root", "--email", "root@example.test");

        Assert.Equal(1, code);
        Assert.Contains("is already used by another account", output, StringComparison.Ordinal);
        await _factory.UpdateAsync(async db => Assert.Equal(asEmail ? "someone" : "root@example.test", (await db.Users.SingleAsync(Ct)).Username));
        var audit = await LastAuditAsync();
        Assert.Equal("admin-cli.refused", audit.Action);
        Assert.StartsWith("create-admin root: The user name 'root' or the email 'root@example.test' is already used", audit.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("root@corp.example.test", null)]
    [InlineData("root", "someone@example.test")]
    public async Task Create_admin_refuses_a_principal_name_or_address_before_asking_for_the_password(string username, string? email)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User
            {
                Username = "someone", Email = "someone@example.test", PrincipalName = "Root@Corp.example.test",
                Created = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        });
        var asked = false;
        using var input = new InputThen(() =>
        {
            asked = true;
            return Task.CompletedTask;
        }, "Good-pass-word-1");

        var (code, output) = await RunAsync(input, ["create-admin", username, .. email is null ? Array.Empty<string>() : ["--email", email]]);

        Assert.Equal(1, code);
        Assert.Contains("is already used by another account", output, StringComparison.Ordinal);
        Assert.False(asked);
        await _factory.UpdateAsync(async db => Assert.Equal("someone", (await db.Users.SingleAsync(Ct)).Username));
    }

    /// <summary>Runs <paramref name="meanwhile"/> while the password is being typed, then answers with it.</summary>
    private sealed class InputThen(Func<Task> meanwhile, string password) : TextReader
    {
        public override string? ReadLine() => throw new NotSupportedException();

        public override async Task<string?> ReadLineAsync()
        {
            await meanwhile();
            return password;
        }

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => await ReadLineAsync();
    }

    /// <summary>Fails the test if the command asks for a password.</summary>
    private sealed class UnreadableInput : TextReader
    {
        public override string? ReadLine() => throw new InvalidOperationException("The password was asked for.");

        public override Task<string?> ReadLineAsync() => throw new InvalidOperationException("The password was asked for.");

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("The password was asked for.");
    }

    [Fact]
    public async Task Set_ldap_ca_installs_the_directory_ca_where_the_sign_in_page_keeps_it()
    {
        using var data = new TempDirectory();
        using var ca = TestCertificates.CreateCa("CN=Synthetic Directory Root");
        var file = Path.Combine(data.Path, "directory-root.der");
        await File.WriteAllBytesAsync(file, ca.RawData, Ct);

        var (code, output) = await RunAsync(string.Empty, "set-ldap-ca", file);

        Assert.Equal(0, code);
        Assert.Contains("CN=Synthetic Directory Root, valid until", output, StringComparison.Ordinal);
        // The directory here is plain LDAP, so the CA only counts once TLS is on; the command says so.
        Assert.Contains("isn't set to LDAPS or StartTLS", output, StringComparison.Ordinal);
        var authority = _factory.Services.GetRequiredService<LdapCertificateAuthority>();
        Assert.Equal(Path.Combine(_factory.DataPath, "certs", LdapCertificateAuthority.FileName), authority.FilePath);
        Assert.Equal(ca.RawData, Assert.Single(authority.GetTrust().Certificates).RawData);
        var audit = await LastAuditAsync();
        Assert.Equal(("ldap.ca", "LDAP CA certificate uploaded", "command line"), (audit.Action, audit.Detail, audit.Username));

        // Piped in as PEM ("-"), it replaces the previous one, as an upload on the page does.
        using var next = TestCertificates.CreateCa("CN=Synthetic Next Root");
        Assert.Equal(0, (await RunAsync(next.ExportCertificatePem(), "set-ldap-ca", "-")).Code);
        Assert.Equal(next.RawData, Assert.Single(authority.GetTrust().Certificates).RawData);
    }

    [Fact]
    public async Task Set_ldap_ca_refuses_what_the_upload_refuses_and_keeps_the_installed_ca()
    {
        using var data = new TempDirectory();
        using var ca = TestCertificates.CreateCa("CN=Synthetic Kept Root");
        using var key = System.Security.Cryptography.ECDsa.Create();
        Assert.Equal(0, (await RunAsync(ca.ExportCertificatePem(), "set-ldap-ca", "-")).Code);
        var big = Path.Combine(data.Path, "big.pem");
        await File.WriteAllTextAsync(big, new string('A', 70 * 1024), Ct);

        var withKey = await RunAsync(ca.ExportCertificatePem() + "\n" + new string(key.ExportPkcs8PrivateKeyPem()), "set-ldap-ca", "-");
        var notACertificate = await RunAsync("not a certificate", "set-ldap-ca", "-");
        var tooBig = await RunAsync(string.Empty, "set-ldap-ca", big);
        var missing = await RunAsync(string.Empty, "set-ldap-ca", Path.Combine(data.Path, "missing.pem"));
        var nothingPiped = await RunAsync(string.Empty, "set-ldap-ca", "-");

        Assert.All([withKey, notACertificate, tooBig, missing, nothingPiped], result => Assert.Equal(1, result.Code));
        Assert.Contains("without a private key", withKey.Output, StringComparison.Ordinal);
        Assert.Contains("at most 64 KB", tooBig.Output, StringComparison.Ordinal);
        Assert.Contains("There's no file at", missing.Output, StringComparison.Ordinal);
        Assert.Contains("Pipe the PEM file in", nothingPiped.Output, StringComparison.Ordinal);
        Assert.Equal(ca.RawData, Assert.Single(_factory.Services.GetRequiredService<LdapCertificateAuthority>().GetTrust().Certificates).RawData);
        Assert.Equal("admin-cli.refused", (await LastAuditAsync()).Action);
        Assert.Null(AdminCommands.Parse(["set-ldap-ca"]));
    }

    private async Task<(int Code, string Output)> RunAsync(string input, params string[] args)
    {
        using var reader = new StringReader(input);
        return await RunAsync(reader, args);
    }

    private async Task<(int Code, string Output)> RunAsync(TextReader input, params string[] args)
    {
        var command = AdminCommands.Parse(args) ?? throw new InvalidOperationException("Not a command: " + string.Join(' ', args));
        using var writer = new StringWriter();
        var code = await AdminCommands.RunAsync(command, _factory.Services, input, writer);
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

    [Fact]
    public async Task Set_ldap_ca_writes_into_the_data_folder_of_a_headless_install()
    {
        using var data = new TempDirectory();
        using var ca = TestCertificates.CreateCa("CN=Synthetic Headless Root");
        using var earlier = TestCertificates.CreateCa("CN=Synthetic Earlier Root");
        var file = Path.Combine(data.Path, "root.pem");
        await File.WriteAllTextAsync(file, ca.ExportCertificatePem(), TestContext.Current.CancellationToken);
        // A running web app that already binds with an earlier CA's trust folder.
        var web = LdapCertificateAuthority.ForDataPath(data.Path);
        Assert.Equal((true, null), await web.SaveAsync(earlier.RawData, TestContext.Current.CancellationToken));
        var webFolder = web.GetTrust(withDirectory: true).Directory!;
        using var output = new StringWriter();
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "set-ldap-ca", file], TextReader.Null, output));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await File.ReadAllTextAsync(Path.Combine(data.Path, "certs", LdapCertificateAuthority.FileName), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Contains("Installed the directory's CA certificate", output.ToString(), StringComparison.Ordinal);
        // The command's own folder is there, and the web app's earlier one wasn't removed under a bind that may use it.
        Assert.True(Directory.Exists(webFolder));
        Assert.Equal(2, Directory.GetDirectories(Path.GetDirectoryName(webFolder)!).Length);
        // The web app moves to the new CA on its next connection; earlier folders go at its next start.
        Assert.Equal(ca.RawData, Assert.Single(web.GetTrust(withDirectory: true).Certificates).RawData);
    }

    [Fact]
    public async Task A_fresh_install_gets_its_first_admin()
    {
        using var data = new TempDirectory();
        using var created = new StringWriter();
        using var listed = new StringWriter();
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "create-admin", "first"], new StringReader("First-pass-word-1\n"), created));
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "list-admins"], TextReader.Null, listed));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Contains("Created the Admin account first", created.ToString(), StringComparison.Ordinal);
        Assert.Contains("first (id ", listed.ToString(), StringComparison.Ordinal);
        Assert.Contains("can sign in yes", listed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_that_changes_access_tells_a_running_web_app_through_the_database()
    {
        using var data = new TempDirectory();
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        string? beforeReset, afterReset, afterList;
        long generationBeforeList, generationAfterList;
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "create-admin", "first"], new StringReader("First-pass-word-1\n"), TextWriter.Null));
            beforeReset = SharedStamp(data.Path);
            // A command that changes no account or session leaves the stamp alone (this collection runs on its own, so
            // nothing else moves the process-wide generation meanwhile).
            generationBeforeList = AccessGeneration.Current;
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "list-admins"], TextReader.Null, TextWriter.Null));
            generationAfterList = AccessGeneration.Current;
            afterList = SharedStamp(data.Path);
            // A new password ends the account's sessions; the web app's forward-auth cache has to hear about it.
            Assert.Equal(0, await AdminCli.TryRunAsync(["admin", "set-password", "first"], new StringReader("Second-pass-word-2\n"), TextWriter.Null));
            afterReset = SharedStamp(data.Path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Equal(generationBeforeList, generationAfterList);
        Assert.Equal(beforeReset, afterList);
        Assert.NotNull(afterReset);
        Assert.NotEqual(beforeReset, afterReset);
    }

    internal static string? SharedStamp(string dataPath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dataPath, DatabaseSetup.DatabaseFileName)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Json FROM Settings WHERE Name = $name";
        command.Parameters.AddWithValue("$name", SharedAccessStamp.SharedSection);
        return command.ExecuteScalar() as string;
    }
}
