using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Import;

/// <summary>
/// The <c>import</c> command: <c>dotnet HomePort.Web.dll import --db organizr.db --config config.php [--apply]
/// [--include-sessions] [--skip-secrets] [--webroot &lt;dir&gt;] [--let-people-join &lt;group&gt;]</c>. A dry run unless <c>--apply</c> is given. Uses the same data
/// folder and keys as the web app (<c>HomePort__DataPath</c>), so imported secrets are readable by it.
/// </summary>
internal static class ImportCli
{
    public const string Usage = """
        Usage: dotnet HomePort.Web.dll import --db <organizr.db> --config <config.php> [options]

          --apply              Write the import (default: dry run, nothing is written)
          --include-sessions   Keep Organizr's unexpired sessions (not recommended after a compromise)
          --skip-secrets       Don't import passwords, tokens and API keys; enter them again in HomePort
          --webroot <dir>      Organizr's web root, to copy uploaded tab images and avatars
          --let-people-join <group>
                               Let people from Organizr into this group, which was set up in HomePort and has the level of
                               theirs. Once for each group. Without it, an import that would do that stops. The dry run
                               lists the groups, the people and what they could open.

        HomePort's data folder comes from HomePort__DataPath, as for the web app.
        """;

    /// <returns>The process exit code, or null when <paramref name="args"/> isn't the import command.</returns>
    public static async Task<int?> TryRunAsync(string[] args, TextWriter? output = null)
    {
        if (args is not ["import", ..])
        {
            return null;
        }

        output ??= Console.Out;
        if (Parse(args[1..]) is not { } command)
        {
            await output.WriteLineAsync(Usage);
            return 2;
        }

        return await RunHostAsync(command, output);
    }

    /// <summary>
    /// Starts HomePort's services (data folder, keys, database) without the web server and runs the command.
    /// <paramref name="configure"/> lets tests point it at their own data folder.
    /// </summary>
    internal static async Task<int> RunHostAsync(Command command, TextWriter output, Action<WebApplicationBuilder>? configure = null)
    {
        try
        {
            var builder = WebApplication.CreateBuilder();
            // No log output at all: EF Core and the importer log failures with SQL, exception text and stack traces, which
            // could hold imported data, and appsettings' per-category levels would override a minimum level. The console
            // shows only the report or a fixed message.
            builder.Logging.ClearProviders();
            configure?.Invoke(builder);
            var options = builder.AddHomePortHosting();
            builder.AddHomePortData(options.ResolvedDataPath, options.SecretFileFolder);
            builder.AddHomePortMail();
            // A mail server can be checked against the uploaded CA, as in the web app.
            builder.Services.TryAddSingleton<CustomCertificateAuthority>();
            builder.Services.Configure<IntegrationHttpOptions>(http => http.CustomCaPath = HomepageSetup.CustomCaPath(options));
            await using var app = builder.Build();
            await app.MigrateHomePortDataAsync();
            var since = AccessGeneration.Current;
            var exitCode = await RunAsync(command, app.Services, options.ResolvedDataPath, output);
            // The web app may be running: tell its forward-auth cache about revoked sessions and replaced accounts. Only
            // an applied import that succeeded wrote anything; a dry run's (or a failed run's) rolled-back transaction can
            // still have moved this process's counter.
            if (command.Apply && exitCode == 0)
            {
                await AccessGeneration.PublishAsync(app.Services.GetRequiredService<IAccessGenerationStore>(), since, CancellationToken.None);
                // Nothing runs in the background here: the messages to Admins' old addresses go out now.
                var outbox = app.Services.GetRequiredService<MailOutbox>();
                if (outbox.Queued > 0)
                {
                    await output.WriteLineAsync("Telling the old email addresses of Admins that they were changed...");
                    await outbox.SendQueuedAsync(CancellationToken.None);
                    if (outbox.ServerSilent)
                    {
                        await output.WriteLineAsync("The mail server didn't answer, so not all of those messages were sent. The import itself is done.");
                    }
                }
            }

            return exitCode;
        }
        catch (Exception exception) when (exception is not ImportException)
        {
            // Starting HomePort's services failed (for example an unreadable data folder) before the import began.
            await output.WriteLineAsync($"Import failed: {ImportRunner.UnexpectedError} ({exception.GetType().Name})");
            return 1;
        }
    }

    /// <summary>Runs the parsed command against HomePort's services and prints the report or the failure.</summary>
    internal static async Task<int> RunAsync(Command command, IServiceProvider services, string dataPath, TextWriter output)
    {
        var (report, error) = await ImportRunner.RunAsync(
            services.GetRequiredService<IServiceScopeFactory>(), command.Apply, command.Database, command.Config, dataPath, command.Options);
        if (error is not null || report is null)
        {
            await output.WriteLineAsync("Import failed: " + error + report?.JoiningText().ReplaceLineEndings(output.NewLine));
            return 1;
        }

        await output.WriteLineAsync(report.ToText());
        return 0;
    }

    internal sealed record Command(string Database, string Config, bool Apply, ImportOptions Options);

    internal static Command? Parse(string[] args)
    {
        string? database = null, config = null, webRoot = null;
        var join = new List<string>();
        bool apply = false, sessions = false, skipSecrets = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--db" when i + 1 < args.Length:
                    database = args[++i];
                    break;
                case "--config" when i + 1 < args.Length:
                    config = args[++i];
                    break;
                case "--webroot" when i + 1 < args.Length:
                    webRoot = args[++i];
                    break;
                case "--let-people-join" when i + 1 < args.Length:
                    join.Add(args[++i]);
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--include-sessions":
                    sessions = true;
                    break;
                case "--skip-secrets":
                    skipSecrets = true;
                    break;
                default:
                    return null;
            }
        }

        return database is null || config is null
            ? null
            : new Command(database, config, apply, new ImportOptions { IncludeSessions = sessions, SkipSecrets = skipSecrets, WebRoot = webRoot, LetPeopleJoin = join, ActorUsername = "command line" });
    }
}
