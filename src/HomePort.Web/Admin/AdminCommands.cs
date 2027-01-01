using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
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

    internal sealed record Command(
        string Name, string? User = null, string? Provider = null, string? Subject = null, string? Issuer = null, bool Force = false, string? Email = null,
        string? CertificatePath = null, AdminTokenCommand.Options? Token = null, string? Plan = null, string? Code = null);

    /// <summary>A command's outcome: what to print, and whether it worked.</summary>
    private sealed record Outcome(string Message, AdminError? Error = null)
    {
        public static Outcome Refused(string message) => new(message, new AdminError(StatusCodes.Status409Conflict, message));
    }

    internal static Command? Parse(string[] args) => args switch
    {
        ["list-admins"] => new("list-admins"),
        // A name starting with "-" is a misplaced option (create-admin --email x), never a user name. An email may start
        // with one (-alice@example.com is valid), so only a value that isn't an email is taken for an option there.
        ["create-admin", var user] when !user.StartsWith('-') => new("create-admin", user),
        ["create-admin", var user, "--email", var email] when !user.StartsWith('-') && (!email.StartsWith('-') || UserRules.IsValidEmail(email.Trim())) =>
            new("create-admin", user, Email: email),
        ["local-account", var user] when !user.StartsWith('-') => new("local-account", user),
        ["set-password", var user] => new("set-password", user),
        ["reset-2fa", var user] => new("reset-2fa", user),
        ["link-ldap", var user] => new("link-ldap", user),
        ["make-local", var user] => new("make-local", user),
        ["link-oidc", var user, var provider, var subject] => new("link-oidc", user, provider.ToLowerInvariant(), subject),
        ["link-oidc", var user, var provider, var subject, "--issuer", var issuer] => new("link-oidc", user, provider.ToLowerInvariant(), subject, issuer),
        ["unlink", var user, var provider] => new("unlink", user, provider.ToLowerInvariant()),
        ["unlink", var user, var provider, "--force"] => new("unlink", user, provider.ToLowerInvariant(), Force: true),
        ["set-ldap-ca", var path] when path.Length > 0 => new("set-ldap-ca", CertificatePath: path),
        ["create-token", .. var rest] when AdminTokenCommand.Parse(rest) is { } token => new("create-token", Token: token),
        ["setup-token"] => new("setup-token"),
        ["reset-address"] => new("reset-address"),
        ["reset-https"] => new("reset-https"),
        ["approve-plan", var plan] when !plan.StartsWith('-') => new("approve-plan", Plan: plan),
        ["approve-plan", var plan, "--code", var code] when !plan.StartsWith('-') && code.Length > 0 => new("approve-plan", Plan: plan, Code: code),
        ["approve-plan", var plan, "--for", var user] when !plan.StartsWith('-') && !user.StartsWith('-') => new("approve-plan", User: user, Plan: plan),
        ["approve-plan", var plan, "--for", var user, "--code", var code] when !plan.StartsWith('-') && !user.StartsWith('-') && code.Length > 0 => new("approve-plan", User: user, Plan: plan, Code: code),
        ["approve-plan", var plan, "--code", var code, "--for", var user] when !plan.StartsWith('-') && !user.StartsWith('-') && code.Length > 0 => new("approve-plan", User: user, Plan: plan, Code: code),
        _ => null,
    };

    /// <summary>Runs <paramref name="command"/>, prints what happened and returns the exit code (0 done, 1 refused).</summary>
    public static async Task<int> RunAsync(Command command, IServiceProvider services, TextReader input, TextWriter output)
    {
        // Whether a single sign-on link still gets someone in depends on the provider's discovery document and client
        // secret file; read them the way sign-in does first (this is a separate process with its own cache), before any
        // write transaction.
        var files = command.Name is "list-admins" or "unlink"
            ? await SignInMethods.PrepareAsync(services.GetRequiredService<IServiceScopeFactory>(), CancellationToken.None)
            : SecretFiles.None;

        if (command.Name == "list-admins")
        {
            await ListAdminsAsync(services, files, output);
            return 0;
        }

        if (command.Name == "create-admin")
        {
            return await CreateAdminAsync(services, command, input, output);
        }

        if (command.Name == "local-account")
        {
            return await LocalAccountAsync(services, command, input, output);
        }

        if (command.Name == "set-ldap-ca")
        {
            return await SetLdapCaAsync(services, command, input, output);
        }

        if (command.Name == "create-token")
        {
            return await AdminTokenCommand.RunAsync(command, services, output);
        }

        if (command.Name == "setup-token")
        {
            return await SetupTokenAsync(services, command, output);
        }

        if (command.Name == "reset-address")
        {
            var reset = false;
            await InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
            {
                reset = await Address.AddressChanges.ResetAsync(AdminCall.ForCommandLine(scope), CancellationToken.None);
                return null;
            }, CancellationToken.None));
            var compose = services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().Compose;
            await output.WriteLineAsync((reset
                    ? "HomePort uses the Compose values for its address and network again. A running HomePort picks this up within a few seconds."
                    : "HomePort already uses the Compose values for its address and network.") + Environment.NewLine +
                $"Public address: {(string.IsNullOrWhiteSpace(compose.PublicUrl) ? "none" : compose.PublicUrl)}" + Environment.NewLine +
                $"Trusted proxies: {(compose.TrustedProxyNetworks is { Count: > 0 } networks ? string.Join(", ", networks) : "this machine only")}");
            return 0;
        }

        if (command.Name == "reset-https")
        {
            var reset = false;
            await InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
            {
                reset = await Https.HttpsAdmin.ResetAsync(AdminCall.ForCommandLine(scope), CancellationToken.None);
                return null;
            }, CancellationToken.None));
            await output.WriteLineAsync(reset
                ? "HomePort's own HTTPS is off, and its http port answers on every address again. A running HomePort picks this up within a few seconds."
                : "HomePort's own HTTPS is already off, and its http port isn't closed on any address.");
            return 0;
        }

        if (command.Name == "approve-plan")
        {
            return await PlanCommand.RunAsync(services, command, input, output, !Console.IsInputRedirected);
        }

        // Asked before the write transaction starts (typing takes a while, and so may the identity provider), and only
        // for an account that exists.
        string? password = null;
        string? issuer = null;
        if (command.Name is "set-password" or "link-oidc" &&
            !await InScopeAsync(services, (_, db) => db.Users.AnyAsync(u => u.Username == command.User)))
        {
            return await RefuseAsync(services, command, output, NoSuchUser(command.User!));
        }

        if (command.Name == "set-password")
        {
            password = await input.ReadLineAsync();
        }
        else if (command.Name == "link-oidc")
        {
            var (resolved, refusal) = await ResolveIssuerAsync(services, command);
            if (refusal is not null)
            {
                return await RefuseAsync(services, command, output, refusal);
            }

            issuer = resolved;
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
                    "make-local" => Done(await UserSignIns.MakeLocalAsync(scope, Caller, user.Id, CancellationToken.None),
                        $"{user.Username} is local now; directory sign-in is off."),
                    "link-oidc" => await LinkOidcAsync(scope, db, user, command, issuer!),
                    _ => await UnlinkAsync(scope, user, command, files),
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

    private static async Task ListAdminsAsync(IServiceProvider services, SecretFiles files, TextWriter output)
    {
        var lines = await InScopeAsync(services, async (scope, db) =>
        {
            var settings = scope.GetRequiredService<SettingsStore>();
            var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section);
            var admins = await db.Users.AsNoTracking().Where(u => u.GroupId <= GroupLevels.CoAdmin).OrderBy(u => u.GroupId).ThenBy(u => u.Username).ToListAsync();
            var ids = admins.Select(a => a.Id).ToList();
            var links = await db.ExternalLogins.AsNoTracking().Where(l => ids.Contains(l.UserId)).ToListAsync();
            var twoFactor = await UserSignIns.WithTwoFactorAsync(db, CancellationToken.None);
            var following = await ShipMode.IsOnAsync(db, CancellationToken.None);
            var result = new List<string>
            {
                following ? $"HomePort takes its people from SHIP ({await ShipMode.AddressAsync(db, CancellationToken.None)}): they only sign in there. Only the Local account signs in with a password."
                    : ldap.UsedForSignIn
                    ? $"Sign-in checks the directory ({PasswordSignIn.DirectoryIssuer(ldap)}), mode {ldap.Mode}."
                    : ldap.Damaged ? DirectoryDamaged
                    : ldap.Mode == LdapSettings.External ? "Sign-in is set to the directory only, but no directory is set up: nobody signs in with a password." : "Sign-in checks HomePort passwords only.",
            };
            var usable = 0;
            foreach (var admin in admins)
            {
                var canSignIn = !admin.Disabled && !admin.Locked && await SignInMethods.HasAnyAsync(scope, admin, [], files, CancellationToken.None);
                usable += canSignIn && admin.GroupId == GroupLevels.Admin ? 1 : 0;
                var own = links.Where(l => l.UserId == admin.Id && l.Provider != HomePort.Import.OrganizrImport.ImportProvenanceProvider).Select(l => l.Provider).Order(StringComparer.Ordinal).ToList();
                var flags = string.Concat(admin.Disabled ? ", disabled" : string.Empty, admin.Locked ? ", locked" : string.Empty);
                result.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{Printable(admin.Username)} (id {admin.Id}, {(admin.GroupId == GroupLevels.Admin ? "Admin" : "Co-Admin")}{flags}): from {admin.AuthSource}, " +
                    $"password {YesNo(!string.IsNullOrEmpty(admin.PasswordHash))}, two-factor {YesNo(twoFactor.Contains(admin.Id))}, " +
                    $"links {(own.Count == 0 ? "none" : string.Join(", ", own))}, can sign in {YesNo(canSignIn)}{(admin.IsLocalAccount ? $", the Local account (only at {LocalAccount.SignInPath})" : string.Empty)}"));
            }

            if (usable == 0)
            {
                result.Add($"No Admin can sign in right now. Use {(following ? "admin local-account" : OneOf(["create-admin", .. WaysIn(ldap)]))} (see docs/admin-cli.md).");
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

    /// <summary>
    /// Creates a local account in the Admin group, for a fresh install with nobody to import (or to get back in when no
    /// Admin can sign in). The name and email are checked before the password is asked for, and again when it's saved.
    /// </summary>
    private static async Task<int> CreateAdminAsync(IServiceProvider services, Command command, TextReader input, TextWriter output)
    {
        // A pasted line break or other control character would end up in the name, the audit log and every page.
        if (command.User!.Any(char.IsControl) || command.Email?.Any(char.IsControl) == true)
        {
            return await RefuseAsync(services, command, output, "The user name and email can't contain line breaks or other control characters.");
        }

        var username = command.User!.Trim();
        var email = string.IsNullOrWhiteSpace(command.Email) ? null : command.Email.Trim();
        // The same collision rule as saving it (UserRules.CreateAsync): anyone's user name, principal name or primary address.
        if (await InScopeAsync(services, async (_, db) =>
                await Users.Identity.UserIdentity.TakenByAsync(db, username, 0, CancellationToken.None) is not null ||
                (email is not null && await Users.Identity.UserIdentity.TakenByAsync(db, email, 0, CancellationToken.None) is not null)))
        {
            return await RefuseAsync(services, command, output, Taken(username, email));
        }

        if (UserRules.UsernameProblem(username, null) is { } unusable)
        {
            return await RefuseAsync(services, command, output, unusable + ".");
        }

        var password = await input.ReadLineAsync();
        Outcome? outcome = null;
        await InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
        {
            outcome = await CreateAdminAccountAsync(scope, db, username, email, password);
            return outcome.Error;
        }, CancellationToken.None));

        if (outcome!.Error is not null)
        {
            return await RefuseAsync(services, command, output, outcome.Message);
        }

        // There's an Admin now, so the setup token is dead: don't leave it in a file for someone to paste.
        if (services.GetService<HomePort.Web.Hosting.HomePortOptions>() is { } options)
        {
            AdminApi.SetupTokenStartup.Forget(options);
        }

        await output.WriteLineAsync(outcome.Message);
        return 0;
    }

    /// <summary>
    /// Makes the Local account, or gives it a new password, authenticator and recovery codes: the way back in when
    /// nobody can reach the admin pages. Prints the key and codes once; they're nowhere else.
    /// </summary>
    private static async Task<int> LocalAccountAsync(IServiceProvider services, Command command, TextReader input, TextWriter output)
    {
        if (command.User!.Any(char.IsControl))
        {
            return await RefuseAsync(services, command, output, "The user name can't contain line breaks or other control characters.");
        }

        var password = await input.ReadLineAsync();
        if (PasswordProblem(password) is { } problem)
        {
            return await RefuseAsync(services, command, output, problem);
        }

        var secret = Totp.NewSecret();
        IReadOnlyList<string>? codes = null;
        AdminError? error = null;
        await InScopeAsync(services, (scope, db) => AdminWrite.RunAsync(db, async () =>
        {
            (codes, error) = await LocalAccount.SaveAsync(AdminCall.ForCommandLine(scope), command.User, password!, secret, null, null, CancellationToken.None);
            return error;
        }, CancellationToken.None));
        if (error is not null)
        {
            return await RefuseAsync(services, command, output, error.Message);
        }

        // There's an Admin now, as after create-admin.
        if (services.GetService<HomePort.Web.Hosting.HomePortOptions>() is { } options)
        {
            AdminApi.SetupTokenStartup.Forget(options);
        }

        await output.WriteLineAsync(string.Join(Environment.NewLine,
        [
            $"The Local account {Printable(command.User!.Trim())} is ready. It signs in only at {LocalAccount.SignInPath} on HomePort.",
            $"Add this key to your authenticator app: {secret}",
            "Recovery codes, each works once. Keep them somewhere safe; they won't be shown again:",
            .. codes!.Select(code => "  " + code),
        ]));
        return 0;
    }

    private static async Task<Outcome> CreateAdminAccountAsync(IServiceProvider scope, HomePortDb db, string username, string? email, string? password)
    {
        if (PasswordProblem(password) is { } problem)
        {
            return Outcome.Refused(problem);
        }

        if (await ShipMode.IsOnAsync(db, CancellationToken.None))
        {
            return Outcome.Refused("HomePort takes its people from SHIP, so an Admin made here couldn't sign in. Use admin local-account to get in without SHIP.");
        }

        var time = scope.GetRequiredService<TimeProvider>();
        var (user, error) = await UserRules.CreateAsync(db, username, password, email, emailRequired: false, time, CancellationToken.None);
        if (error is not null)
        {
            // The same rules as adding a user on the Users page: lengths, a valid email, and nobody else using either.
            return Outcome.Refused(error.Message.Contains("already taken", StringComparison.Ordinal) ? Taken(username, email) : error.Message);
        }

        var others = (await db.Users.Where(u => u.GroupId == GroupLevels.Admin).OrderBy(u => u.Username).Select(u => u.Username).ToListAsync())
            .Select(Printable).ToList();
        user!.GroupId = GroupLevels.Admin;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        AdminAudit.Add(db, Caller, time, "user.create", $"{AdminAudit.Describe("User", user.Id, user.Username)}: Admin" +
                                                       (others.Count > 0 ? ", while other Admins exist" : string.Empty));
        await db.SaveChangesAsync();

        var lines = new List<string> { $"Created the Admin account {user.Username} (id {user.Id.ToString(CultureInfo.InvariantCulture)})." };
        if (others.Count > 0)
        {
            lines.Add($"Note: there {(others.Count == 1 ? "was already an Admin" : "were already Admins")} ({string.Join(", ", others)}). " +
                      "If this account is only for getting back in, check that one of them can sign in again, then sign in as that Admin " +
                      "and delete or disable this one on the Users page (nobody can delete or disable the account they're signed in with).");
        }

        var ldap = await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
        var signIn = SignInLink(scope.GetService<HomePort.Web.Hosting.HomePortOptions>()?.PublicUrl);
        lines.Add("Next steps:");
        if (ldap.Damaged && !await ldap.LocalPasswordWorksAsync(db, user, CancellationToken.None))
        {
            lines.Add("  1. " + DirectoryDamaged + " To get in, use admin local-account.");
        }
        else if (ldap is { Mode: LdapSettings.External, Damaged: false })
        {
            // Directory-only sign-in never checks a HomePort password, so this one can't be used to sign in. The name has no
            // control characters (checked before it was created), so it can always be quoted.
            var quoted = Quote(user.Username) ?? throw new InvalidOperationException("A new account's name has control characters.");
            lines.Add("  1. Sign-in is set to the directory only (external), so this password can't be used. Give the account a way in:");
            if (ldap.UsedForSignIn)
            {
                lines.Add($"     admin link-ldap {quoted}   (then sign in with its directory password), or");
            }

            lines.Add($"     admin link-oidc {quoted} <provider> <subject>   (then sign in with single sign-on).");
            // OidcAccounts applies a provider's group mappings at every sign-in when it updates groups, Admins included.
            lines.Add("     A provider that updates groups at every sign-in moves the account to whatever its group mappings give, so use one");
            lines.Add("     that keeps HomePort's groups, or whose mappings make this identity an Admin (link-oidc says when a provider updates groups).");
            lines.Add("     Or have an Admin who can sign in switch the mode to both at /admin/signin.");
        }
        else
        {
            lines.Add($"  1. Sign in at {signIn} as {user.Username}.");
        }

        lines.Add("  2. Turn on two-factor sign-in for it at /account/security.");
        lines.Add("  3. Set up the directory or single sign-on at /admin/signin and /admin/oidc.");
        lines.Add("Moving from Organizr? Its import leaves this account as it is; an Organizr user with the same name is skipped, and one with the same id gets another. " +
                  "See docs/import.md and the cutover steps in docs/admin-cli.md.");
        return new Outcome(string.Join(Environment.NewLine, lines));
    }

    /// <summary>
    /// <c>set-ldap-ca</c>: installs the directory's CA with the same checks and storage as Upload CA certificate on
    /// /admin/signin (<see cref="LdapCertificateAuthority.SaveAsync"/>, audited as <c>ldap.ca</c>), for an install where
    /// nobody can sign in yet: directory-only sign-in over LDAPS or StartTLS needs the CA before the first sign-in.
    /// <c>-</c> reads PEM from standard input, so the file needn't be copied into the container first.
    /// </summary>
    private static async Task<int> SetLdapCaAsync(IServiceProvider services, Command command, TextReader input, TextWriter output)
    {
        var (upload, problem) = command.CertificatePath == "-" ? await ReadPemAsync(input) : ReadCertificateFile(command.CertificatePath!);
        if (problem is not null)
        {
            return await RefuseAsync(services, command, output, problem);
        }

        var authority = services.GetRequiredService<LdapCertificateAuthority>();
        var (saved, error) = await authority.SaveAsync(upload!, CancellationToken.None);
        if (!saved)
        {
            return await RefuseAsync(services, command, output, error!);
        }

        var ldap = await InScopeAsync(services, async (scope, db) =>
        {
            AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "ldap.ca", "LDAP CA certificate uploaded");
            await db.SaveChangesAsync();
            return await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
        });
        if (error is not null)
        {
            // Stored, but the trust folder can't be written yet: LDAP over TLS is refused until it can.
            await output.WriteLineAsync(error);
            return 1;
        }

        var certificates = authority.GetTrust().Certificates;
        await output.WriteLineAsync($"Installed the directory's CA certificate ({certificates.Count.ToString(CultureInfo.InvariantCulture)} certificate(s)) as {authority.FilePath}:");
        foreach (var certificate in certificates)
        {
            await output.WriteLineAsync($"  {Printable(certificate.Subject)}, valid until {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}");
        }

        await output.WriteLineAsync("HomePort uses it from the next directory connection, without a restart. The directory's certificate must chain to it " +
                                    "and name the server as the LDAP settings write it (an IP address only works when the certificate lists it).");
        if (!ldap.Endpoints().UseSsl && !ldap.UseStartTls)
        {
            await output.WriteLineAsync("Note: the directory isn't set to LDAPS or StartTLS, so the CA only counts once it is.");
        }

        await output.WriteLineAsync("Check it with Test LDAP at /admin/signin, or by signing in with a directory account.");
        return 0;
    }

    private const string CertificateTooBig = "Use a CA certificate (PEM or DER) of at most 64 KB, without a private key.";

    /// <summary>PEM text from standard input, at most <see cref="CustomCertificateAuthority.MaxFileBytes"/> characters.</summary>
    private static async Task<(byte[]? Upload, string? Problem)> ReadPemAsync(TextReader input)
    {
        var buffer = new char[CustomCertificateAuthority.MaxFileBytes + 1];
        var read = await input.ReadBlockAsync(buffer.AsMemory(), CancellationToken.None);
        return read == 0 ? (null, "No certificate given. Pipe the PEM file in, for example: docker exec -i homeport dotnet HomePort.Web.dll admin set-ldap-ca - < ca.pem")
            : read > CustomCertificateAuthority.MaxFileBytes ? (null, CertificateTooBig)
            : (System.Text.Encoding.UTF8.GetBytes(buffer, 0, read), null);
    }

    /// <summary>The file's bytes, refused before reading when it's bigger than <see cref="CustomCertificateAuthority.MaxFileBytes"/>.</summary>
    private static (byte[]? Upload, string? Problem) ReadCertificateFile(string path)
    {
        try
        {
            var file = new FileInfo(Path.GetFullPath(path));
            if (!file.Exists)
            {
                return (null, $"There's no file at {Printable(path)}. Inside the container, use a path the container sees, or - to pipe the file in.");
            }

            return file.Length > CustomCertificateAuthority.MaxFileBytes ? (null, CertificateTooBig) : (File.ReadAllBytes(file.FullName), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "The file couldn't be read. Check the path and that HomePort's user may read it.");
        }
    }

    /// <summary>
    /// Where the new Admin signs in: the sign-in page under PublicUrl's path (a query or fragment in it is dropped), with
    /// <c>?local=1</c>, which shows the password form and skips any automatic redirect to single sign-on.
    /// </summary>
    internal static string SignInLink(string? publicUrl) =>
        Uri.TryCreate(publicUrl?.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/signin?local=1"
            : "/signin?local=1 on HomePort";

    private static string Taken(string username, string? email) =>
        email is null
            ? $"The user name '{username}' is already used by another account (as a user name, long sign-in name or email)."
            : $"The user name '{username}' or the email '{email}' is already used by another account.";

    /// <summary>Why a password typed for the command can't be used, or null. Never repeats the password.</summary>
    internal static string? PasswordProblem(string? password) =>
        string.IsNullOrEmpty(password) ? "No password given. Type it when asked, or pipe it in on standard input."
        : password.Length < PasswordDialog.MinimumLength ? $"Use a password of at least {PasswordDialog.MinimumLength.ToString(CultureInfo.InvariantCulture)} characters."
        : UserRules.CheckPassword(password)?.Message;

    private const string DirectoryDamaged =
        "The directory settings can't be read, so only the Local account signs in with a password, or without one the Admins with a HomePort password of their own.";

    private static async Task<Outcome> SetPasswordAsync(IServiceProvider scope, HomePortDb db, User user, string? password)
    {
        if (user.IsLocalAccount)
        {
            return Outcome.Refused($"{user.Username} is the Local account. Use admin local-account {user.Username} to give it a new password, authenticator and recovery codes.");
        }

        if (PasswordProblem(password) is { } problem)
        {
            return Outcome.Refused(problem);
        }

        user.PasswordHash = UserRules.HashPassword(user, password!);
        user.PasswordFromDirectory = false;
        user.RotateSecurityStamp();
        AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "user.password-reset", AdminAudit.Describe("User", user.Id, user.Username));
        await db.SaveChangesAsync();
        var ended = await UserRules.RevokeSessionsAsync(db, user.Id, scope.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, CancellationToken.None);

        var message = $"Password set for {user.Username}; {ended.ToString(CultureInfo.InvariantCulture)} session(s) signed out.";
        var ldap = await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
        if (await ShipMode.FollowsAsync(db, user, CancellationToken.None))
        {
            message += Environment.NewLine + "Note: HomePort takes its people from SHIP, so this password only works once that's turned off. To get in without SHIP, use admin local-account.";
        }
        else if (ldap.Damaged)
        {
            message += Environment.NewLine + "Note: " + DirectoryDamaged;
        }
        else if (ldap.Mode == LdapSettings.External)
        {
            message += Environment.NewLine + "Note: sign-in is set to the directory only (external), so this password works once the mode is both or internal.";
        }

        var linked = await LinkedSignIns.AfterPasswordAsync(db, scope.GetRequiredService<SettingsStore>(), user.Id, CancellationToken.None);
        if (linked.Count > 0)
        {
            message += Environment.NewLine + $"Note: {LinkedSignIns.Names(linked)} can still sign in to this account. If one isn't theirs, remove it with 'admin unlink <user> <provider>' ({string.Join(", ", linked.Select(l => l.Id))}).";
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

    /// <summary>
    /// Checks the provider and subject, then gets the issuer to store: <c>--issuer</c> as given, else the <c>issuer</c> of
    /// the provider's discovery document, fetched the way sign-in fetches it (HTTPS only, http just for this machine).
    /// Sign-in matches links on the tokens' <c>iss</c>, which the provider says equals that value exactly, so nothing is
    /// worked out from the URL. Runs before the write transaction: the provider may take a while to answer.
    /// </summary>
    private static async Task<(string? Issuer, string? Refusal)> ResolveIssuerAsync(IServiceProvider services, Command command)
    {
        if (OidcPresets.Find(command.Provider) is not { } preset)
        {
            return (null, $"There's no provider '{command.Provider}'. Use one of: {string.Join(", ", OidcPresets.All.Select(p => p.Id))}.");
        }

        // Stored exactly as given: sign-in matches the provider's sub (or Entra's oid) without trimming anything.
        if (string.IsNullOrWhiteSpace(command.Subject) || command.Subject.Length > 200)
        {
            return (null, "The subject must be 1 to 200 characters and not only spaces.");
        }

        if (command.Issuer is not null)
        {
            return command.Issuer.Length is > 0 and <= 500 ? (command.Issuer, null) : (null, "The issuer must be 1 to 500 characters.");
        }

        var provider = await InScopeAsync(services, async (scope, _) =>
            (await OidcConfig.LoadAsync(scope.GetRequiredService<SettingsStore>(), CancellationToken.None)).GetProvider(preset.Id));
        var name = preset.NameFor(provider);
        var askForIssuer = $"Pass the issuer with --issuer: the \"iss\" claim of {name}'s tokens, exactly" +
                           (preset.IsEntra ? " (https://login.microsoftonline.com/<tenant id>/v2.0 for Entra ID)." : ".");
        if (preset.DiscoveryUrlFor(provider) is not { } discoveryUrl)
        {
            return (null, $"{name} has no discovery URL in HomePort's settings. {askForIssuer}");
        }

        string? issuer;
        try
        {
            issuer = (await services.GetRequiredService<OidcHttp>().GetDiscoveryAsync(discoveryUrl, fresh: true, CancellationToken.None)).Issuer;
        }
        catch (OidcConfigurationException exception)
        {
            return (null, $"{exception.Message} {askForIssuer}");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException)
        {
            return (null, $"{name}'s discovery document couldn't be read. {askForIssuer}");
        }

        // Entra's multi-tenant documents (common, organizations) name a placeholder, not a tenant.
        return issuer is { Length: > 0 and <= 500 } && !issuer.Contains('{', StringComparison.Ordinal)
            ? (issuer, null)
            : (null, $"{name}'s discovery document names no usable issuer. {askForIssuer}");
    }

    private static async Task<Outcome> LinkOidcAsync(IServiceProvider scope, HomePortDb db, User user, Command command, string issuer)
    {
        if (user.IsLocalAccount)
        {
            return Outcome.Refused(LocalAccount.NoOtherSignIn);
        }

        var preset = OidcPresets.Find(command.Provider)!;
        // Linking to SHIP by hand is how an Admin settles whose account it is.
        var following = await ShipMode.IsOnAsync(db, CancellationToken.None);
        var subject = command.Subject!;
        if (following && !await ShipMode.IsShipAsync(db, preset.Id, issuer, CancellationToken.None))
        {
            return Outcome.Refused((await ShipAccountSignIn.LinkProblemAsync(db, preset.Id, issuer, subject, user.Id, CancellationToken.None))!);
        }

        var config = await OidcConfig.LoadAsync(scope.GetRequiredService<SettingsStore>(), CancellationToken.None);
        var name = preset.NameFor(config.GetProvider(preset.Id));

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
            return new Outcome($"{Printable(user.Username)} is already linked to that {name} identity." + DemotionWarning(user, config, preset.Id, name) + BlockedNote(user));
        }

        if (await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == preset.Id))
        {
            return Outcome.Refused($"{Printable(user.Username)} is already linked to a different {name} identity. Remove it first: " +
                                   (Quote(user.Username) is { } quoted ? $"admin unlink {quoted} {preset.Id}" : NameNeedsRenaming));
        }

        if (following && await ShipAccountSignIn.LinkProblemAsync(db, preset.Id, issuer, subject, user.Id, CancellationToken.None) is { } problem)
        {
            return Outcome.Refused(problem);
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

        return new Outcome(message + DemotionWarning(user, config, preset.Id, name) + BlockedNote(user));
    }

    /// <summary>
    /// For an Admin or Co-Admin linked to a provider that updates groups at every sign-in: OidcAccounts applies its group
    /// mapping then, Admins included (only the last active Admin is kept), so a recovery account can lose its group.
    /// </summary>
    private static string DemotionWarning(User user, OidcConfig config, string providerId, string name) =>
        user.GroupId <= GroupLevels.CoAdmin && config.GetProvider(providerId).ShouldUpdateGroups(config.Global)
            ? Environment.NewLine + $"Warning: {name} updates groups at every sign-in, so signing in with it can move {Printable(user.Username)} out of the " +
              $"{(user.GroupId == GroupLevels.Admin ? "Admin" : "Co-Admin")} group, to whatever its group mappings give. For a recovery account, " +
              $"sign in another way, or turn off updating groups for {name} at /admin/oidc first."
            : string.Empty;

    private static async Task<Outcome> UnlinkAsync(IServiceProvider scope, User user, Command command, SecretFiles files)
    {
        var (removal, refused) = await UserSignIns.RemoveLinksAsync(scope, Caller, user.Id, command.Provider, files, CancellationToken.None);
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
            var ldap = await scope.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section);
            var refusal = $"That's {Printable(user.Username)}'s last way to sign in, so nothing was removed. ";
            if (Quote(user.Username) is not { } name)
            {
                return Outcome.Refused(refusal + NameNeedsRenaming + " Or add --force.");
            }

            if (await ShipMode.FollowsAsync(scope.GetRequiredService<HomePortDb>(), user, CancellationToken.None))
            {
                return Outcome.Refused(refusal + "HomePort takes its people from SHIP, and nothing else would tie this account to its person there. " +
                                       "A password doesn't help while that's on. Or add --force.");
            }

            var ways = WaysIn(ldap);
            return Outcome.Refused(refusal +
                                   (ways.Count > 0 ? $"Give the account another way in first ({OneOf([.. ways.Select(way => $"admin {way} {name}")])}), " : string.Empty) +
                                   $"reset its two-factor sign-in if it can't be completed any more (admin reset-2fa {name}), " +
                                   "or check that its other sign-in method still works (admin list-admins). Or add --force.");
        }

        return new Outcome($"Removed {user.Username}'s {command.Provider} link." +
                           (removal.ComesBack ? Environment.NewLine + "Note: HomePort follows SHIP and still knows whose account this is, so their next sign-in with SHIP links it again." : string.Empty) +
                           (removal.CanStillSignIn ? string.Empty : Environment.NewLine + $"{user.Username} has no way to sign in now."));
    }

    private static Outcome Done(AdminError? error, string message) => error is null ? new Outcome(message) : Outcome.Refused(error.Message);

    private static string NoSuchUser(string username) => $"There's no account named '{username}'.";

    private static string BlockedNote(User user) =>
        user.Disabled || user.Locked
            ? Environment.NewLine + $"Note: the account is {(user.Disabled ? "disabled" : "locked")}, so it can't sign in until an admin changes that on the Users page."
            : string.Empty;

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>The commands that give an account a way in with these sign-in settings: a password unless only the directory is checked, the directory link while sign-in uses it.</summary>
    private static List<string> WaysIn(LdapSettings ldap) =>
        [.. new[] { ldap.Mode != LdapSettings.External ? "set-password" : null, ldap.UsedForSignIn ? "link-ldap" : null }.OfType<string>()];

    private static string OneOf(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " or " + items[^1];

    /// <summary>A name from the database as the terminal shows it: control characters (escape sequences, line breaks) become <c>?</c>.</summary>
    private static string Printable(string value) => new([.. value.Select(c => char.IsControl(c) ? '?' : c)]);

    /// <summary>Said instead of a command for a name <see cref="Quote"/> can't put in one.</summary>
    internal const string NameNeedsRenaming = "This account's name contains control characters, so no command is printed for it; an Admin can reset its password or two-factor sign-in from the Users page instead.";

    /// <summary>
    /// The exact user name as one word for a POSIX shell, for the commands printed here: as it is when that's safe, else
    /// in single quotes. Null when it has control characters: those can't be shown safely, and a command with them
    /// replaced could name a different account, so callers print <see cref="NameNeedsRenaming"/> instead.
    /// </summary>
    internal static string? Quote(string value) =>
        value.Length == 0 || value.Any(char.IsControl) ? null
        : value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '@' or '+' or ',' or ':' or '/') ? value
        : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Prints the setup token from the data folder's setup-token file while no Admin exists (the image has no <c>cat</c>),
    /// alone on standard output. Audited without the token.
    /// </summary>
    private static async Task<int> SetupTokenAsync(IServiceProvider services, Command command, TextWriter output)
    {
        if (await InScopeAsync(services, (_, db) => db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin)))
        {
            return await RefuseAsync(services, command, Console.Error,
                "HomePort has an Admin, so setup is closed and there's no setup token. Make an API token with create-token instead.");
        }

        var path = AdminApi.SetupOptions.TokenPath(services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>());
        var token = File.Exists(path) ? (await File.ReadAllTextAsync(path)).Trim() : string.Empty;
        if (!token.StartsWith(AdminApi.SetupToken.Prefix, StringComparison.Ordinal))
        {
            return await RefuseAsync(services, command, Console.Error,
                "There's no setup-token file. HomePort writes one at startup while no Admin exists, unless HomePort__Setup__Enabled or " +
                "HomePort__Setup__TokenFile is false. Restart HomePort, or use create-admin.");
        }

        var ends = File.GetLastWriteTimeUtc(path) + AdminApi.SetupToken.Lifetime;
        if (ends <= services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime)
        {
            return await RefuseAsync(services, command, Console.Error,
                "The setup token ran out (it works for an hour after HomePort starts). Restart HomePort for a new one, or use create-admin.");
        }

        await InScopeAsync(services, async (scope, db) =>
        {
            AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "admin-cli.setup-token", "The setup token was read from the data folder");
            return await db.SaveChangesAsync();
        });
        await Console.Error.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"The setup token, valid until {ends:HH:mm} UTC, for POST /api/admin/v1/setup:"));
        await output.WriteLineAsync(token);
        return 0;
    }

    /// <summary>Prints why, and records the refusal in a transaction of its own (the command's was rolled back).</summary>
    internal static async Task<int> RefuseAsync(IServiceProvider services, Command command, TextWriter output, string message)
    {
        await InScopeAsync(services, async (scope, db) =>
        {
            // What was typed, without control characters (a refused name may hold a line break).
            var who = command.User is null ? string.Empty : " " + Printable(command.User);
            AdminAudit.Add(db, Caller, scope.GetRequiredService<TimeProvider>(), "admin-cli.refused", $"{command.Name}{who}: {message}",
                command.Name == "approve-plan" ? AdminVia.CommandLine.Stamp : null);
            return await db.SaveChangesAsync();
        });
        await output.WriteLineAsync(message);
        return 1;
    }

    internal static async Task<T> InScopeAsync<T>(IServiceProvider services, Func<IServiceProvider, HomePortDb, Task<T>> work)
    {
        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}
