using HomePort.Data;
using HomePort.Web.Import;
using HomePort.Web.Mail;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

/// <summary>Tests that swap the process-wide console and environment run on their own, never next to other tests.</summary>
[CollectionDefinition(nameof(ProcessWideState), DisableParallelization = true)]
public sealed class ProcessWideState;

[Collection(nameof(ProcessWideState))]
public sealed class ImportCliConsoleTests
{
    [Fact]
    public async Task An_unexpected_failure_prints_only_the_fixed_message_no_logs_sql_or_stack_traces()
    {
        using var data = new TempDirectory();
        using var organizr = new OrganizrFixture();
        string[] dryRun = ["import", "--db", organizr.DatabasePath, "--config", organizr.ConfigPath];
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        var (previousOut, previousError) = (Console.Out, Console.Error);
        using var console = new StringWriter();
        using var output = new StringWriter();
        int? exitCode;
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            // A first run creates and migrates the database; then a missing table makes the real import fail inside EF Core.
            Assert.Equal(0, await ImportCli.TryRunAsync(dryRun, TextWriter.Null));
            BreakDatabase(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName));

            Console.SetOut(console);
            Console.SetError(console);
            exitCode = await ImportCli.TryRunAsync([.. dryRun, "--apply"], output);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Equal(1, exitCode);
        Assert.Equal("Import failed: " + ImportRunner.UnexpectedError, output.ToString().Trim());
        var logged = console.ToString();
        Assert.DoesNotContain("fail:", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("Categories", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", logged, StringComparison.Ordinal);
        Assert.Empty(logged.Trim());
    }

    [Fact]
    public async Task Only_an_applied_import_tells_a_running_web_app_about_access_changes()
    {
        using var data = new TempDirectory();
        using var organizr = new OrganizrFixture();
        string[] dryRun = ["import", "--db", organizr.DatabasePath, "--config", organizr.ConfigPath];
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        string? afterApply, afterDryRun, afterReapply;
        bool dryRunMovedTheCounter;
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await ImportCli.TryRunAsync([.. dryRun, "--apply"], TextWriter.Null));
            afterApply = AdminCliHostTests.SharedStamp(data.Path);
            // The dry run rewrites the imported users in a transaction it rolls back, which still moves this process's
            // counter; nothing else runs next to this collection.
            var generation = AccessGeneration.Current;
            Assert.Equal(0, await ImportCli.TryRunAsync(dryRun, TextWriter.Null));
            dryRunMovedTheCounter = AccessGeneration.Current != generation;
            afterDryRun = AdminCliHostTests.SharedStamp(data.Path);
            Assert.Equal(0, await ImportCli.TryRunAsync([.. dryRun, "--apply"], TextWriter.Null));
            afterReapply = AdminCliHostTests.SharedStamp(data.Path);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.True(dryRunMovedTheCounter);
        Assert.Equal(afterApply, afterDryRun);
        Assert.NotNull(afterReapply);
        Assert.NotEqual(afterDryRun, afterReapply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_that_changes_an_admins_address_tells_the_old_one_before_it_ends(bool uploadedCa)
    {
        var (authority, certificate) = SelfService.FakeSmtpServer.MakeCertificates();
        using var disposeAuthority = authority;
        using var disposeCertificate = certificate;
        await using var smtp = new SelfService.FakeSmtpServer(uploadedCa ? certificate : null);
        using var data = new TempDirectory();
        if (uploadedCa)
        {
            var path = Path.Combine(data.Path, "certs", "custom-ca.pem");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, authority.ExportCertificatePem(), TestContext.Current.CancellationToken);
        }

        using var organizr = new OrganizrFixture();
        string[] apply = ["import", "--db", organizr.DatabasePath, "--config", organizr.ConfigPath, "--apply"];
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, TextWriter.Null));
            await ChangeAsync(data.Path, async db =>
            {
                (await db.Users.FirstAsync(u => u.GroupId == GroupLevels.Admin && u.Email != null)).Email = "before-import@example.test";
                await new SettingsStore(db, TimeProvider.System).SaveAsync(MailSettings.Section, new MailSettings
                {
                    Host = "127.0.0.1", Port = smtp.Port, FromAddress = "homeport@example.test",
                    Security = uploadedCa ? MailSettings.SecurityStartTls : MailSettings.SecurityNone, UseCustomCertificate = uploadedCa,
                }, TestContext.Current.CancellationToken);
            });
            using var output = new StringWriter();
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, output));
            Assert.Contains("Telling the old email addresses of Admins", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("didn't answer", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        var mail = Assert.Single(smtp.Messages, m => m.To == "before-import@example.test");
        Assert.Equal("Your HomePort email address was changed", mail.Subject);
        await ChangeAsync(data.Path, async db => Assert.Equal("command line", (await db.AuditLog.OrderBy(a => a.Id).LastAsync(a => a.Action == AdminEmailChanges.Action)).Username));
    }

    [Fact]
    public async Task An_import_stops_telling_old_addresses_once_the_mail_server_does_not_answer()
    {
        await using var smtp = new SelfService.FakeSmtpServer { Hang = new TaskCompletionSource().Task };
        using var data = new TempDirectory();
        using var organizr = new OrganizrFixture();
        string[] apply = ["import", "--db", organizr.DatabasePath, "--config", organizr.ConfigPath, "--apply"];
        var (previousDataPath, previousTimeout) = (Environment.GetEnvironmentVariable("HomePort__DataPath"), Mailer.Timeout);
        using var output = new StringWriter();
        var (alice, admin, adminName) = (0, 0, string.Empty);
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, TextWriter.Null));
            await ChangeAsync(data.Path, async db =>
            {
                // The import makes this one an Admin again, with Organizr's password.
                var first = await db.Users.FirstAsync(u => u.GroupId == GroupLevels.Admin && u.Email != null);
                (admin, adminName, first.GroupId, first.Email) = (first.Id, first.Username, GroupLevels.CoAdmin, "admin-before@example.test");
                first.PasswordHash = "$2y$10$" + new string('b', 53);
                // The import makes this one an ordinary account again.
                var other = await db.Users.SingleAsync(u => u.Username == "alice");
                (alice, other.GroupId, other.Email) = (other.Id, GroupLevels.CoAdmin, "alice-before@example.test");
                // Another password than Organizr's, in the same form, so the import puts Organizr's back.
                other.PasswordHash = "$2y$10$" + new string('a', 53);
                await new SettingsStore(db, TimeProvider.System).SaveAsync(MailSettings.Section, new MailSettings
                {
                    Host = "127.0.0.1", Port = smtp.Port, FromAddress = "homeport@example.test", Security = MailSettings.SecurityNone,
                }, TestContext.Current.CancellationToken);
            });
            Mailer.Timeout = TimeSpan.FromSeconds(1);
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, output));
        }
        finally
        {
            Mailer.Timeout = previousTimeout;
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Equal(1, smtp.Hung);
        Assert.Contains("The mail server didn't answer, so not all of those messages were sent.", output.ToString(), StringComparison.Ordinal);
        await ChangeAsync(data.Path, async db =>
        {
            Assert.Equal(2, await db.AuditLog.CountAsync(a => a.Action == AdminEmailChanges.Action && a.Username == "command line"));
            // What later looks at the log go by.
            var promoted = $"User {admin} '{adminName}'";
            Assert.Equal($"{promoted}: email, password, group 1 to 0, from Organizr", (await db.AuditLog.SingleAsync(a => a.Action == "user.update" && a.Detail!.StartsWith(promoted))).Detail);
            Assert.Equal($"User {alice} 'alice': email, password, group 1 to 4, from Organizr", (await db.AuditLog.SingleAsync(a => a.Action == "user.update" && a.Detail!.Contains("'alice'"))).Detail);
        });
    }

    [Fact]
    public async Task An_import_says_how_many_old_addresses_got_no_message()
    {
        using var data = new TempDirectory();
        using var organizr = new OrganizrFixture();
        organizr.Execute($"""
            WITH RECURSIVE n(i) AS (SELECT 100 UNION ALL SELECT i + 1 FROM n WHERE i < {100 + MailOutbox.Capacity + 2})
            INSERT INTO users SELECT i, 'co' || i, NULL, 'co' || i || '@old.example.test', NULL, 'Co-Admin', 1, 0, NULL, NULL, 'internal' FROM n
            """);
        string[] apply = ["import", "--db", organizr.DatabasePath, "--config", organizr.ConfigPath, "--apply"];
        var previousDataPath = Environment.GetEnvironmentVariable("HomePort__DataPath");
        using var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", data.Path);
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, TextWriter.Null));
            organizr.Execute("UPDATE users SET email = 'co' || id || '@new.example.test' WHERE id >= 100");
            Assert.Equal(0, await ImportCli.TryRunAsync(apply, output));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HomePort__DataPath", previousDataPath);
        }

        Assert.Contains("3 Admin(s) got a new email address without a message to their old one", output.ToString(), StringComparison.Ordinal);
        await ChangeAsync(data.Path, async db => Assert.Equal(MailOutbox.Capacity + 3, await db.AuditLog.CountAsync(a => a.Action == AdminEmailChanges.Action)));
    }

    private static async Task ChangeAsync(string dataPath, Func<HomePortDb, Task> change)
    {
        var path = Path.Combine(dataPath, DatabaseSetup.DatabaseFileName);
        await using var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options);
        await change(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static void BreakDatabase(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE Categories";
        command.ExecuteNonQuery();
    }
}
