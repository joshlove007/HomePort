using HomePort.Data;
using HomePort.Web.Import;
using Microsoft.Data.Sqlite;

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

    private static void BreakDatabase(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE Categories";
        command.ExecuteNonQuery();
    }
}
