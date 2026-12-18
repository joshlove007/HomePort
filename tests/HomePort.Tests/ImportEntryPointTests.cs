using System.Net;
using HomePort.Data;
using HomePort.Web.Import;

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
        Assert.Contains("Import from Organizr", await allowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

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
        Assert.Null(ImportCli.Parse(["--db", "a.db", "--config", "c.php", "--unknown"]));
    }
}
