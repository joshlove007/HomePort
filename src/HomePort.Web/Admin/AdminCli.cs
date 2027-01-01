using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Hosting;
using HomePort.Data;

namespace HomePort.Web.Admin;

/// <summary>
/// The <c>admin</c> command, for getting into HomePort when the web pages can't help (the first day after an import, a
/// lost phone, a broken single sign-on link): <c>dotnet HomePort.Web.dll admin &lt;command&gt;</c>, in the container
/// <c>docker exec -it homeport dotnet HomePort.Web.dll admin ...</c>. Handled before the web host starts. Uses the same
/// data folder and keys as the web app (<c>HomePort__DataPath</c>); the web app may keep running. See docs/admin-cli.md.
/// </summary>
internal static class AdminCli
{
    public const string Usage = """
        Usage: dotnet HomePort.Web.dll admin <command>

          list-admins                        The Admin and Co-Admin accounts and how each can sign in
          create-admin <user> [--email <email>]
                                             Create a local Admin account (for a fresh install); the password
                                             is read from standard input
          local-account <user>               Create the Local account, the emergency Admin that signs in at
                                             /signin/local, or give it a new password, authenticator key and
                                             recovery codes; the password is read from standard input
          set-password <user>                Set the account's HomePort password, read from standard input
          reset-2fa <user>                   Turn off the account's two-factor sign-in
          link-ldap <user>                   Make it a directory account, linked to the configured directory
                                             under its own user name
          make-local <user>                  Remove its directory link and stop directory sign-in; requires a
                                             HomePort password
          link-oidc <user> <provider> <subject> [--issuer <issuer>]
                                             Link a single sign-on identity (Entra ID: the user's object id)
          unlink <user> <provider> [--force] Remove the account's link for a provider (or ldap)
          set-ldap-ca <file>                 Install the directory's CA certificate (PEM or DER, root and
                                             intermediates, no private key), as Upload CA certificate on
                                             /admin/signin does; <file> - reads PEM from standard input
          setup-token                        Print a fresh install's setup token (from <data>/setup-token)
          reset-address                      Go back to the Compose values for HomePort's address, trusted proxies,
                                             frame sites, cookie domain and names, when a saved one locks you out
          reset-https                        Turn HomePort's own HTTPS off and open its http port on every address
                                             again, when those settings lock you out
          approve-plan <id> [--for <user>] [--code <code>]
                                             Show and confirm a plan; High risk needs an Admin's current
                                             two-factor code (prompted when --code is omitted)
        """ + "\n" + AdminTokenCommand.Usage + "\n\n" + """
        <user> is the HomePort user name. Every command is recorded in the audit log as "command line".
        HomePort's data folder comes from HomePort__DataPath, as for the web app. See docs/admin-cli.md.
        """;

    /// <summary>Where to find the subject for <c>link-oidc</c>, printed with its usage.</summary>
    public const string SubjectHelp = """
        Finding the subject:
          Entra ID   the user's Object ID: Microsoft Entra admin center > Users > the user > Overview, or
                     az ad user show --id alice@example.com --query id -o tsv
          Others     the "sub" claim of the person's ID token. Many providers show it as the user's ID in
                     their admin pages (Keycloak: Users > the user > ID).
        The issuer is read from the provider's discovery document (its "issuer"), as sign-in reads it. When HomePort
        can't fetch it, pass --issuer with the tokens' "iss" claim; it's stored exactly as given.
        """;

    /// <returns>The process exit code, or null when <paramref name="args"/> isn't the admin command.</returns>
    public static async Task<int?> TryRunAsync(string[] args, TextReader? input = null, TextWriter? output = null)
    {
        if (args is not ["admin", ..])
        {
            return null;
        }

        output ??= Console.Out;
        if (AdminCommands.Parse(args[1..]) is not { } command)
        {
            // Usage after a mistake goes to standard error, so a script capturing a token never mistakes it for one.
            await (ReferenceEquals(output, Console.Out) ? Console.Error : output).WriteLineAsync(args is ["admin", "link-oidc", ..] ? Usage + Environment.NewLine + SubjectHelp : Usage);
            return 2;
        }

        return await RunHostAsync(command, input ?? (command.Name == "approve-plan" ? new PlanConsoleReader() : new ConsolePasswordReader(output)), output);
    }

    /// <summary>Confirmation is visible; a two-factor code typed after it is not.</summary>
    private sealed class PlanConsoleReader : TextReader
    {
        private bool _confirmed;

        public override string? ReadLine()
        {
            if (!_confirmed)
            {
                _confirmed = true;
                return Console.In.ReadLine();
            }

            var text = new System.Text.StringBuilder();
            while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
            {
                if (key.Key == ConsoleKey.Backspace)
                {
                    text.Length = Math.Max(0, text.Length - 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                }
            }

            Console.WriteLine();
            return text.ToString();
        }

        public override Task<string?> ReadLineAsync() => Task.FromResult(ReadLine());

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => ValueTask.FromResult(ReadLine());
    }

    /// <summary>
    /// Starts HomePort's services (data folder, keys, database) without the web server and runs the command.
    /// <paramref name="configure"/> lets tests point it at their own data folder.
    /// </summary>
    internal static async Task<int> RunHostAsync(AdminCommands.Command command, TextReader input, TextWriter output, Action<WebApplicationBuilder>? configure = null)
    {
        try
        {
            var builder = WebApplication.CreateBuilder();
            // No log output: EF Core logs failures with SQL and values. The console shows only what the command prints.
            builder.Logging.ClearProviders();
            configure?.Invoke(builder);
            var options = builder.AddHomePortHosting();
            builder.AddHomePortData(options.ResolvedDataPath, options.SecretFileFolder);
            // link-oidc reads the provider's discovery document, and the last-way check the Entra certificate, as sign-in does.
            builder.Services.AddOidcHttp();
            builder.Services.AddSingleton<EntraCertificate>();
            builder.Services.AddSingleton<SelfService.RequestLimits>();
            builder.Services.AddReverseProxy().LoadFromMemory([], []);
            builder.Services.AddSingleton<Gate.Proxy.GateSignInLoops>();
            builder.Services.AddSingleton<Gate.Proxy.GateConfig>();
            builder.Services.AddSingleton<Gate.Proxy.GateHealth>();
            // set-ldap-ca stores the directory's CA where the web app reads it, and leaves the trust folders a running web
            // app may be binding with alone.
            builder.Services.AddSingleton(_ => LdapCertificateAuthority.ForDataPath(options.ResolvedDataPath, removeEarlierFolders: false));
            await using var app = builder.Build();
            await app.MigrateHomePortDataAsync();
            await Address.AddressSettings.LoadAsync(app.Services, options, CancellationToken.None);
            var since = AccessGeneration.Current;
            try
            {
                return await AdminCommands.RunAsync(command, app.Services, input, output);
            }
            finally
            {
                // The web app may be running: tell its forward-auth cache about revoked sessions and changed accounts.
                await AccessGeneration.PublishAsync(app.Services.GetRequiredService<IAccessGenerationStore>(), since, CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            // Only the kind of failure: an exception message could quote data from the database. Never on standard output.
            await (ReferenceEquals(output, Console.Out) ? Console.Error : output).WriteLineAsync($"The admin command failed ({exception.GetType().Name}).");
            return 1;
        }
    }

    /// <summary>
    /// Reads the password from the terminal without showing it (asked twice), or the first line of standard input when
    /// it's redirected (<c>echo ... | docker exec -i homeport ...</c>).
    /// </summary>
    private sealed class ConsolePasswordReader(TextWriter output) : TextReader
    {
        private bool _asked;

        public override string? ReadLine()
        {
            if (Console.IsInputRedirected)
            {
                return Console.In.ReadLine();
            }

            if (_asked)
            {
                return null;
            }

            _asked = true;
            var first = ReadHidden("New password: ");
            var second = ReadHidden("Repeat it: ");
            if (first != second)
            {
                output.WriteLine("The passwords don't match.");
                return null;
            }

            return first;
        }

        public override Task<string?> ReadLineAsync() => Task.FromResult(ReadLine());

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => ValueTask.FromResult(ReadLine());

        // set-ldap-ca - reads a whole PEM file, only ever from redirected input (nothing is typed at a terminal).
        public override int Read() => Console.IsInputRedirected ? Console.In.Read() : -1;

        private string ReadHidden(string prompt)
        {
            output.Write(prompt);
            output.Flush();
            var text = new System.Text.StringBuilder();
            while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
            {
                if (key.Key == ConsoleKey.Backspace)
                {
                    text.Length = Math.Max(0, text.Length - 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                }
            }

            output.WriteLine();
            return text.ToString();
        }
    }
}
