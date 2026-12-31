using System.Globalization;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;

namespace HomePort.Web.Admin;

/// <summary>
/// <c>admin create-token --for &lt;admin&gt; (--agent &lt;what runs it&gt; | --name &lt;name&gt;) [--scopes a,b]
/// [--days N | --never-expires] [--from &lt;networks&gt;] [--out &lt;file&gt;]</c>: an API token made on the server, for an agent that has a shell on the box.
/// The token goes only to standard output (alone on its line, nothing else there) or to <c>--out</c>, a file only its
/// owner can read (mode 600); never to the log or the audit log. <c>admin:high</c> can't be made here: an Admin makes it
/// on the API tokens page.
/// </summary>
internal static class AdminTokenCommand
{
    public const string Usage = """
          create-token --for <user> (--agent <what runs it> | --service <what runs it> --owns <owner> | --name <name>)
                       [--scopes <a,b>] [--days <n> | --never-expires] [--from <networks>] [--out <file>]
                                             Make an API token for an Admin: --agent for an AI agent ("Claude Code
                                             on nas"; admin API scopes, default read,config:plan so every change
                                             waits for an Admin's approval, 7 days, at most 30), --service for an
                                             integration that may only change its own items (--owns rigging, ship
                                             or external; default read,config:plan, 90 days), --name for a script
                                             (--scopes required). --never-expires is for a --service
                                             token with --from only. Prints only the token, or writes it to --out
                                             (mode 600)
        """;

    internal sealed record Options(string For, string? Agent, string? Name, IReadOnlyList<string>? Scopes, int? Days, string? From, string? Out)
    {
        /// <summary>--service: what runs the service token (<see cref="Agent"/> is null then).</summary>
        public string? Service { get; init; }

        /// <summary>--owns: whose items a service token may change.</summary>
        public string? Owns { get; init; }

        public bool NeverExpires { get; init; }
    }

    /// <summary>A service token's default scopes: it reads and proposes; a person approves.</summary>
    public static IReadOnlyList<string> ServiceDefaults { get; } = [AgentScopes.Read, AgentScopes.ConfigPlan];

    private static readonly string[] KindOptions = ["--agent", "--service", "--name"];

    /// <summary>The options after <c>create-token</c>, or null when they don't make a command (prints the usage).</summary>
    public static Options? Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var neverExpires = false;
        for (var i = 0; i < args.Count; i += 2)
        {
            // The one option without a value.
            if (args[i] == "--never-expires" && !neverExpires)
            {
                neverExpires = true;
                i--;
                continue;
            }

            if (args[i] is not ("--for" or "--agent" or "--service" or "--owns" or "--name" or "--scopes" or "--days" or "--from" or "--out") || i + 1 >= args.Count ||
                !values.TryAdd(args[i], args[i + 1]))
            {
                return null;
            }
        }

        int? days = null;
        if (values.TryGetValue("--days", out var text))
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                return null;
            }

            days = parsed;
        }

        if (neverExpires && days is not null)
        {
            return null;
        }

        // Exactly one of --agent, --service and --name says what the token is for; --owns goes with --service only.
        var kinds = KindOptions.Count(values.ContainsKey);
        if (!values.TryGetValue("--for", out var owner) || kinds != 1 || values.ContainsKey("--service") != values.ContainsKey("--owns"))
        {
            return null;
        }

        return new Options(owner, values.GetValueOrDefault("--agent"), values.GetValueOrDefault("--name"),
            values.TryGetValue("--scopes", out var scopes) ? scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null,
            days, values.GetValueOrDefault("--from"), values.GetValueOrDefault("--out"))
        {
            Service = values.GetValueOrDefault("--service"),
            Owns = values.GetValueOrDefault("--owns"),
            NeverExpires = neverExpires,
        };
    }

    public static async Task<int> RunAsync(AdminCommands.Command command, IServiceProvider services, TextWriter output)
    {
        var options = command.Token!;
        var service = options.Service is not null;
        var agent = options.Agent is not null || service;
        var scopes = options.Scopes ?? (service ? ServiceDefaults : agent ? AgentScopes.AgentDefaults : []);
        if (scopes.Contains(AgentScopes.AdminHigh))
        {
            return await AdminCommands.RefuseAsync(services, command, Console.Error,
                "admin:high can't be made on the command line: make it on the API tokens page.");
        }

        if (options.Out is { } target && (!IsUsablePath(target) || File.Exists(target) || Directory.Exists(target)))
        {
            return await AdminCommands.RefuseAsync(services, command, Console.Error,
                IsUsablePath(target) ? "That file exists already; name a new one for the token." : "--out needs the path of a new file.");
        }

        var days = options.Days ?? (agent && !service ? ApiTokensAdmin.AgentDefaultDays
            : scopes.Contains(AgentScopes.LogbookWrite) ? ApiTokenRules.MaxDays : ApiTokenRules.DefaultDays);
        ApiTokenRules.NewApiToken? created = null;
        AdminError? error = null;
        await AdminCommands.InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
        {
            (created, error) = await ApiTokensAdmin.CreateAsync(AdminCall.ForCommandLine(scope),
                new ApiTokensAdmin.TokenRequest(options.Name, days, scopes)
                {
                    Kind = service ? ApiToken.KindService : agent ? ApiToken.KindAgent : ApiToken.KindScript,
                    AgentName = options.Agent ?? options.Service,
                    OwnerScope = options.Owns,
                    AllowedNetworks = options.From,
                    ForUser = options.For,
                    NeverExpires = options.NeverExpires,
                }, CancellationToken.None);
            return error;
        }, CancellationToken.None));

        if (error is not null)
        {
            return await AdminCommands.RefuseAsync(services, command, Console.Error, error.Message);
        }

        var ends = created!.Expires == ApiToken.Never ? "which never expires"
            : string.Create(CultureInfo.InvariantCulture, $"ending {created.Expires:yyyy-MM-dd HH:mm} UTC");
        if (options.Out is { } path)
        {
            try
            {
                PrivateFile.Write(path, created.Token + "\n");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The token was made but nobody has it: revoke it rather than leave it working.
                await AdminCommands.InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, () =>
                    ApiTokensAdmin.RevokeAsync(AdminCall.ForCommandLine(scope), created.Id, null, CancellationToken.None), CancellationToken.None));
                return await AdminCommands.RefuseAsync(services, command, Console.Error,
                    File.Exists(path)
                        ? "That file exists already; nothing was written to it and the token was revoked again. Name a new file."
                        : $"Couldn't write the token to that file ({exception.GetType().Name}); it was revoked again.");
            }

            await output.WriteLineAsync($"Made API token {created.Id.ToString(CultureInfo.InvariantCulture)} '{created.Name}', {ends}. It's in {path} (only you can read it).");
            return 0;
        }

        // Standard output gets the token alone, so TOKEN=$(docker exec ...) works; the rest goes to standard error.
        await Console.Error.WriteLineAsync($"Made API token {created.Id.ToString(CultureInfo.InvariantCulture)} '{created.Name}', {ends}. It's shown once:");
        await output.WriteLineAsync(created.Token);
        return 0;
    }

    private static bool IsUsablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            Path.GetFullPath(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }
}
