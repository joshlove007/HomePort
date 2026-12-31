using System.Net;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Import;
using HomePort.Web.Tabs;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class ImportEntryPointTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public ImportEntryPointTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public async Task The_wizard_is_for_admins_only()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("import-admin", GroupLevels.Admin));
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("import-co-admin", GroupLevels.CoAdmin));

        using var allowed = await admin.GetAsync(new Uri("/admin/import", UriKind.Relative), TestContext.Current.CancellationToken);
        using var denied = await coAdmin.GetAsync(new Uri("/admin/import", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var html = await allowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Import from Organizr", html, StringComparison.Ordinal);
        // What it replaces is said before anything is uploaded.
        Assert.Contains("that one replaces HomePort's", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.Contains("people imported before follow Organizr again", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task An_unexpected_failure_prints_a_fixed_message_logs_it_and_writes_nothing()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("DROP TABLE Categories", TestContext.Current.CancellationToken));
        var command = ImportCli.Parse(["--db", organizr.DatabasePath, "--config", organizr.ConfigPath, "--apply"])!;
        using var output = new StringWriter();

        var exitCode = await ImportCli.RunAsync(command, factory.Services, factory.DataPath, output);

        Assert.Equal(1, exitCode);
        Assert.Equal("Import failed: " + ImportRunner.UnexpectedError, output.ToString().Trim());
        Assert.Contains(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Category == typeof(ImportRunner).FullName);
        await factory.UpdateAsync(async db => Assert.Empty(await db.Users.ToListAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task The_wizard_rechecks_that_the_caller_is_still_a_signed_in_admin()
    {
        var admin = await _factory.AddUserAsync("import-recheck-admin", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);
        string sessionId = null!;
        await _factory.UpdateAsync(async db => sessionId = (await db.Sessions.SingleAsync(s => s.UserId == admin.Id, TestContext.Current.CancellationToken)).Id);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, sessionId);
        var scopes = _factory.Services.GetRequiredService<IServiceScopeFactory>();

        Assert.True(await ImportRunner.CallerMayImportAsync(scopes, caller, DateTime.UtcNow, TestContext.Current.CancellationToken));

        await SetAsync(db => db.Users.Single(u => u.Id == admin.Id).GroupId = GroupLevels.CoAdmin);
        Assert.False(await ImportRunner.CallerMayImportAsync(scopes, caller, DateTime.UtcNow, TestContext.Current.CancellationToken));

        await SetAsync(db => db.Users.Single(u => u.Id == admin.Id).GroupId = GroupLevels.Admin);
        await SetAsync(db => db.Sessions.Single(s => s.Id == sessionId).Revoked = true);
        Assert.False(await ImportRunner.CallerMayImportAsync(scopes, caller, DateTime.UtcNow, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_wizard_imports_once_the_admin_confirmed_its_them_and_asks_again_after_that()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        var admin = await factory.AddUserAsync("import-confirming", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        var session = await factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == admin.Id).Select(s => s.Id).SingleAsync(TestContext.Current.CancellationToken));
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, session);
        var people = await factory.QueryAsync(db => db.Users.CountAsync(TestContext.Current.CancellationToken));
        Task<(ImportReport? Report, string? Error, HomePort.Web.Admin.AdminError? Refused)> ApplyAsync(string database) => ImportRunner.ApplyAsync(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, null, database, organizr.ConfigPath, factory.DataPath,
            new ImportOptions(), TestContext.Current.CancellationToken);

        var (report, _, refused) = await ApplyAsync(organizr.DatabasePath);
        Assert.Null(report);
        Assert.Equal("stepup.needs-2fa", refused?.Code);
        Assert.Equal(people, await factory.QueryAsync(db => db.Users.CountAsync(TestContext.Current.CancellationToken)));

        // One that stopped doesn't cost another password.
        Confirmed.Again(factory.Services, caller);
        (_, var error, refused) = await ApplyAsync(organizr.DatabasePath + ".missing");
        Assert.NotNull(error);
        Assert.Null(refused);

        (report, error, refused) = await ApplyAsync(organizr.DatabasePath);
        Assert.Null(refused);
        Assert.Null(error);
        Assert.True(report!.Applied);
        Assert.Equal("stepup.needs-2fa", (await ApplyAsync(organizr.DatabasePath)).Refused?.Code);
    }

    [Fact]
    public void Imported_accounts_can_get_a_password_reset()
    {
        Assert.True(UserRules.HasHomePortPassword(new User { Username = "a", AuthSource = UserRules.LocalSource }));
        Assert.True(UserRules.HasHomePortPassword(new User { Username = "b", AuthSource = OrganizrImport.ImportedAuthSource }));
        // A directory account's local password is what "both" falls back to, and admins' isn't synced, so it can be reset.
        Assert.True(UserRules.HasHomePortPassword(new User { Username = "c", AuthSource = "ldap" }));
        Assert.False(UserRules.HasHomePortPassword(new User { Username = "d", AuthSource = "oidc" }));
        // An account single sign-on created, given a password later (admin set-password), can have it reset too.
        Assert.True(UserRules.HasHomePortPassword(new User { Username = "e", AuthSource = "oidc", PasswordHash = "AQAAAAIAAYagAAAAE-fake-hash" }));
    }

    [Theory]
    [InlineData("images/avatars/abc.png", "/images/avatars/abc.png")]
    [InlineData("images/tabs/from-user-tabs.png", "/images/tabs/from-user-tabs.png")]
    [InlineData("images/tabs/../keys/key.xml", null)]
    [InlineData("https://example.test/a.png", "https://example.test/a.png")]
    public void Avatar_references_from_the_importer_become_image_routes(string stored, string? url)
    {
        Assert.Equal(url, PortalMenu.AvatarUrl(stored, gravatar: false));
    }

    private Task SetAsync(Action<HomePortDb> change) => _factory.UpdateAsync(async db =>
    {
        change(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    });

    [Fact]
    public async Task Other_commands_are_left_to_the_web_host()
    {
        Assert.Null(await ImportCli.TryRunAsync([]));
        Assert.Null(await ImportCli.TryRunAsync(["--urls", "http://localhost:5000"]));
    }

    [Fact]
    public async Task Missing_files_print_the_usage()
    {
        using var output = new StringWriter();

        Assert.Equal(2, await ImportCli.TryRunAsync(["import", "--db", "organizr.db"], output));
        Assert.Contains("--config <config.php>", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Options_are_parsed_and_it_is_a_dry_run_by_default()
    {
        var dryRun = ImportCli.Parse(["--db", "a.db", "--config", "c.php"])!;
        var apply = ImportCli.Parse(["--config", "c.php", "--db", "a.db", "--apply", "--include-sessions", "--skip-secrets", "--webroot", "/www"])!;

        Assert.False(dryRun.Apply);
        Assert.False(dryRun.Options.IncludeSessions);
        Assert.True(apply.Apply);
        Assert.True(apply.Options.IncludeSessions);
        Assert.True(apply.Options.SkipSecrets);
        Assert.Equal("/www", apply.Options.WebRoot);
        Assert.Empty(apply.Options.LetPeopleJoin);
        Assert.Equal(["Trusted", "Close family"], ImportCli.Parse(["--db", "a.db", "--config", "c.php", "--let-people-join", "Trusted", "--let-people-join", "Close family"])!.Options.LetPeopleJoin);
        Assert.Null(ImportCli.Parse(["--db", "a.db", "--config", "c.php", "--let-people-join"]));
        Assert.Null(ImportCli.Parse(["--db", "a.db", "--config", "c.php", "--unknown"]));
    }
}
