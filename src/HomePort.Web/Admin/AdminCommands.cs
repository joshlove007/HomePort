using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>
/// What each <c>admin</c> command does (<see cref="AdminCli"/> parses and hosts them). Every command runs as a full
/// Admin named "command line" (the operator has the server, so they have the database anyway), in one write
/// transaction, and leaves an audit entry, also when it's refused. Passwords are only ever read from standard input.
/// </summary>
internal static class AdminCommands
{
    public static readonly CurrentUser Caller = new(null, "command line", GroupLevels.Admin, null);

    internal sealed record Command(string Name, string? User = null, string? Provider = null, string? Subject = null, string? Issuer = null, bool Force = false);

    /// <summary>A command's outcome: what to print, and whether it worked.</summary>
    private sealed record Outcome(string Message, AdminError? Error = null)
    {
        public static Outcome Refused(string message) => new(message, new AdminError(StatusCodes.Status409Conflict, message));
    }

    internal static Command? Parse(string[] args) => args switch
    {
        ["list-admins"] => new("list-admins"),
        ["set-password", var user] => new("set-password", user),
        ["reset-2fa", var user] => new("reset-2fa", user),
        ["link-ldap", var user] => new("link-ldap", user),
        ["link-oidc", var user, var provider, var subject] => new("link-oidc", user, provider.ToLowerInvariant(), subject),
        ["link-oidc", var user, var provider, var subject, "--issuer", var issuer] => new("link-oidc", user, provider.ToLowerInvariant(), subject, issuer),
        ["unlink", var user, var provider] => new("unlink", user, provider.ToLowerInvariant()),
        ["unlink", var user, var provider, "--force"] => new("unlink", user, provider.ToLowerInvariant(), Force: true),
        _ => null,
    };

    /// <summary>Runs <paramref name="command"/>, prints what happened and returns the exit code (0 done, 1 refused).</summary>
    public static async Task<int> RunAsync(Command command, IServiceProvider services, TextReader input, TextWriter output)
    {
        if (command.Name == "list-admins")
        {
            await ListAdminsAsync(services, output);
            return 0;
        }

        // Asked before the write transaction starts (typing takes a while), and only for an account that exists.
        string? password = null;
        if (command.Name == "set-password")
        {
            if (!await InScopeAsync(services, (_, db) => db.Users.AnyAsync(u => u.Username == command.User)))
            {
                return await RefuseAsync(services, command, output, NoSuchUser(command.User!));
            }

            password = await input.ReadLineAsync();
        }

        Outcome? outcome = null;
        await InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
        {
            outcome = await db.Users.FirstOrDefaultAsync(u => u.Username == command.User) is not { } user
                ? Outcome.Refused(NoSuchUser(command.User!))
                : command.Name switch
                {
                    "set-password" => await SetPasswordAsync(scope, db, user, password),
                    "reset-2fa" => Done(await UserSignIns.ResetTwoFactorAsync(scope, Caller, user.Id, CancellationToken.None),
                        $"Two-factor sign-in is off for {user.Username}. They sign in with their password alone until they set it up again."),
                    "link-ldap" => await LinkDirectoryAsync(scope, user),
                    "link-oidc" => await LinkOidcAsync(scope, db, user, command),
                    _ => await UnlinkAsync(scope, user, command),
                };
            return outcome.Error;
        }, CancellationToken.None));

        if (outcome!.Error is not null)
        {
            return await RefuseAsync(services, command, output, outcome.Message);
        }

        await output.WriteLineAsync(outcome.Message);
        return 0;
    }

    private static async Task ListAdminsAsync(IServiceProvider services, TextWriter output)
    {
        var lines = await InScopeAsync(services, async (scope, db) =>
        {
            var settings = scope.GetRequiredService<SettingsStore>();
            var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section);
            var admins = await db.Users.AsNoTracking().Where(u => u.GroupId <= GroupLevels.CoAdmin).OrderBy(u => u.GroupId).ThenBy(u => u.Username).ToListAsync();
            var ids = admins.Select(a => a.Id).ToList();
            var links = await db.ExternalLogins.AsNoTracking().Where(l => ids.Contains(l.UserId)).ToListAsync();
            var twoFactor = await UserSignIns.WithTwoFactorAsync(db, CancellationToken.None);
            var result = new List<string>
            {
                ldap.UsedForSignIn
                    ? $"Sign-in checks the directory ({PasswordSignIn.DirectoryIssuer(ldap)}), mode {ldap.Mode}."
                    : ldap.Mode == LdapSettings.External ? "Sign-in is set to the directory only, but no directory is set up: nobody signs in with a password." : "Sign-in checks HomePort passwords only.",
            };
            var usable = 0;
            foreach (var admin in admins)
            {
                var canSignIn = !admin.Disabled && !admin.Locked && await SignInMethods.HasAnyAsync(db, settings, admin, [], CancellationToken.None);
                usable += canSignIn && admin.GroupId == GroupLevels.Admin ? 1 : 0;
                var own = links.Where(l => l.UserId == admin.Id && l.Provider != HomePort.Import.OrganizrImport.ImportProvenanceProvider).Select(l => l.Provider).Order(StringComparer.Ordinal).ToList();
                var flags = string.Concat(admin.Disabled ? ", disabled" : string.Empty, admin.Locked ? ", locked" : string.Empty);
                result.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{admin.Username} (id {admin.Id}, {(admin.GroupId == GroupLevels.Admin ? "Admin" : "Co-Admin")}{flags}): from {admin.AuthSource}, " +
                    $"password {YesNo(!string.IsNullOrEmpty(admin.PasswordHash))}, two-factor {YesNo(twoFactor.Contains(admin.Id))}, " +
                    $"links {(own.Count == 0 ? "none" : string.Join(", ", own))}, can sign in {YesNo(canSignIn)}"));
            }

            if (usable == 0)
            {
                result.Add("No Admin can sign in right now. Use set-password or link-ldap (see docs/admin-cli.md).");
            }

            AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "admin-cli.list-admins", $"{admins.Count.ToString(CultureInfo.InvariantCulture)} account(s) listed");
            await db.SaveChangesAsync();
            return result;
        });

        foreach (var line in lines)
        {
            await output.WriteLineAsync(line);
        }
    }

    private static async Task<Outcome> SetPasswordAsync(IServiceProvider scope, HomePortDb db, User user, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return Outcome.Refused("No password given. Type it when asked, or pipe it in on standard input.");
        }

        if (password.Length < PasswordDialog.MinimumLength)
        {
            return Outcome.Refused($"Use a password of at least {PasswordDialog.MinimumLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        if (UserRules.CheckPassword(password) is { } invalid)
        {
            return Outcome.Refused(invalid.Message);
        }

        user.PasswordHash = UserRules.HashPassword(user, password);
        user.RotateSecurityStamp();
        AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "user.password-reset", AdminAudit.Describe("User", user.Id, user.Username));
        await db.SaveChangesAsync();
        var ended = await UserRules.RevokeSessionsAsync(db, user.Id, CancellationToken.None);

        var message = $"Password set for {user.Username}; {ended.ToString(CultureInfo.InvariantCulture)} session(s) signed out.";
        var ldap = await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
        if (ldap.Mode == LdapSettings.External)
        {
            message += Environment.NewLine + "Note: sign-in is set to the directory only (external), so this password works once the mode is both or internal.";
        }

        return new Outcome(message + BlockedNote(user));
    }

    private static async Task<Outcome> LinkDirectoryAsync(IServiceProvider scope, User user)
    {
        if (await UserSignIns.LinkDirectoryAsync(scope, Caller, user.Id, CancellationToken.None) is { } refused)
        {
            return Outcome.Refused(refused.Message);
        }

        var ldap = await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
        var message = $"{user.Username} is a directory account now, linked to {PasswordSignIn.DirectoryIssuer(ldap)} as '{PasswordSignIn.DirectorySubject(DirectoryIdentity.NormalizeName(user.Username))}'.";
        if (!ldap.UsedForSignIn)
        {
            message += Environment.NewLine + "Note: sign-in doesn't use the directory yet. Turn it on (mode both or external) in the sign-in settings.";
        }

        return new Outcome(message + BlockedNote(user));
    }

    private static async Task<Outcome> LinkOidcAsync(IServiceProvider scope, HomePortDb db, User user, Command command)
    {
        if (OidcPresets.Find(command.Provider) is not { } preset)
        {
            return Outcome.Refused($"There's no provider '{command.Provider}'. Use one of: {string.Join(", ", OidcPresets.All.Select(p => p.Id))}.");
        }

        var subject = command.Subject!.Trim();
        if (subject.Length is 0 or > 200)
        {
            return Outcome.Refused("The subject must be 1 to 200 characters.");
        }

        var config = await OidcConfig.LoadAsync(scope.GetRequiredService<SettingsStore>(), CancellationToken.None);
        var name = preset.NameFor(config.GetProvider(preset.Id));
        var issuer = string.IsNullOrWhiteSpace(command.Issuer) ? IssuerFor(preset, config.GetProvider(preset.Id)) : command.Issuer.Trim();
        if (issuer is null or { Length: > 500 })
        {
            return Outcome.Refused($"Can't work out {name}'s issuer from its settings. Pass it with --issuer (the tokens' \"iss\" claim" +
                                   (preset.IsEntra ? ", https://login.microsoftonline.com/<tenant id>/v2.0 for Entra ID)." : ")."));
        }

        var holder = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Provider == preset.Id && l.Issuer == issuer && l.Subject == subject);
        if (holder is not null && holder.UserId != user.Id)
        {
            return Outcome.Refused($"That {name} identity is already linked to account id {holder.UserId.ToString(CultureInfo.InvariantCulture)}. Unlink it there first.");
        }

        var time = scope.GetRequiredService<TimeProvider>();
        if (holder is not null)
        {
            AdminAudit.Add(db, Caller, time, "user.sso-link", $"{AdminAudit.Describe("User", user.Id, user.Username)}: {preset.Id} ({issuer}) was already linked");
            await db.SaveChangesAsync();
            return new Outcome($"{user.Username} is already linked to that {name} identity.");
        }

        if (await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == preset.Id))
        {
            return Outcome.Refused($"{user.Username} is already linked to a different {name} identity. Remove it first: admin unlink {user.Username} {preset.Id}");
        }

        db.ExternalLogins.Add(new ExternalLogin { Provider = preset.Id, Issuer = issuer, Subject = subject, UserId = user.Id, Linked = time.GetUtcNow().UtcDateTime });
        user.RotateSecurityStamp();
        AdminAudit.Add(db, Caller, time, "user.sso-link", $"{AdminAudit.Describe("User", user.Id, user.Username)}: {preset.Id} ({issuer})");
        await db.SaveChangesAsync();

        var message = $"Linked {user.Username} to {name} (issuer {issuer}, subject {subject}).";
        if (!config.IsUsable(preset.Id))
        {
            message += Environment.NewLine + $"Note: {name} isn't switched on yet, so nobody signs in with it until it is.";
        }

        return new Outcome(message + BlockedNote(user));
    }

    private static async Task<Outcome> UnlinkAsync(IServiceProvider scope, User user, Command command)
    {
        var (removal, refused) = await UserSignIns.RemoveLinksAsync(scope, Caller, user.Id, command.Provider, CancellationToken.None);
        if (refused is not null)
        {
            return Outcome.Refused(refused.Message);
        }

        if (removal!.Removed == 0)
        {
            return Outcome.Refused($"{user.Username} has no {command.Provider} link.");
        }

        if (!removal.CanStillSignIn && !command.Force)
        {
            return Outcome.Refused($"That's {user.Username}'s last way to sign in, so nothing was removed. Set a password first (set-password), or add --force.");
        }

        return new Outcome($"Removed {user.Username}'s {command.Provider} link." +
                           (removal.CanStillSignIn ? string.Empty : Environment.NewLine + $"{user.Username} has no way to sign in now."));
    }

    /// <summary>
    /// The issuer a provider's tokens carry, from its discovery URL: OpenID Connect Discovery puts the configuration at
    /// <c>&lt;issuer&gt;/.well-known/openid-configuration</c>. Entra's tokens name the tenant by its id, so a discovery URL
    /// using a domain name (or <c>common</c>) doesn't tell; then null.
    /// </summary>
    internal static string? IssuerFor(OidcPreset preset, OidcProviderSettings settings)
    {
        const string wellKnown = "/.well-known/openid-configuration";
        var discovery = preset.DiscoveryUrlFor(settings);
        if (discovery is null || !discovery.EndsWith(wellKnown, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(discovery[..^wellKnown.Length], UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        if (preset.IsEntra && (issuer.Segments.Length < 2 || !Guid.TryParse(issuer.Segments[1].TrimEnd('/'), out _)))
        {
            return null;
        }

        return issuer.OriginalString;
    }

    private static Outcome Done(AdminError? error, string message) => error is null ? new Outcome(message) : Outcome.Refused(error.Message);

    private static string NoSuchUser(string username) => $"There's no account named '{username}'.";

    private static string BlockedNote(User user) =>
        user.Disabled || user.Locked
            ? Environment.NewLine + $"Note: the account is {(user.Disabled ? "disabled" : "locked")}, so it can't sign in until an admin changes that on the Users page."
            : string.Empty;

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>Prints why, and records the refusal in a transaction of its own (the command's was rolled back).</summary>
    private static async Task<int> RefuseAsync(IServiceProvider services, Command command, TextWriter output, string message)
    {
        await InScopeAsync(services, async (scope, db) =>
        {
            var who = command.User is null ? string.Empty : $" {command.User}";
            AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "admin-cli.refused", $"{command.Name}{who}: {message}");
            return await db.SaveChangesAsync();
        });
        await output.WriteLineAsync(message);
        return 1;
    }

    private static async Task<T> InScopeAsync<T>(IServiceProvider services, Func<IServiceProvider, HomePortDb, Task<T>> work)
    {
        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}
