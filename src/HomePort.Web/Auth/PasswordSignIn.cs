using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

internal enum SignInStatus
{
    Success,
    Failed,
    LockedOut,
}

/// <summary>The outcome of a password check. <see cref="Created"/> is true for a directory account HomePort just created.</summary>
internal sealed record PasswordCheck(SignInStatus Status, User? User = null, string? Method = null, bool Created = false)
{
    public static PasswordCheck Failed { get; } = new(SignInStatus.Failed);

    public static PasswordCheck LockedOut { get; } = new(SignInStatus.LockedOut);
}

/// <summary>
/// Password sign-in as the sign-in page and <c>POST /api/v2/login</c> share it: rate limit, the backends chosen by
/// <see cref="LdapSettings.Mode"/> (docs/spec/auth-and-sso.md §2.1), two-factor codes, then the session and the
/// signed-in hooks.
/// </summary>
internal sealed partial class PasswordSignIn(
    HomePortDb db,
    SettingsStore settingsStore,
    SecretStore secrets,
    LdapDirectory ldap,
    SignInThrottle throttle,
    SignInHooks hooks,
    TimeProvider time,
    ILogger<PasswordSignIn> logger)
{
    public const string LocalMethod = "local";
    public const string LdapMethod = "ldap";

    public Task<SigninSettings> GetSettingsAsync(CancellationToken cancellationToken) =>
        settingsStore.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);

    /// <summary>The secret holding a user's TOTP secret (base32), as the importer writes it.</summary>
    public static string TotpSecretName(int userId) => $"users.{userId.ToString(System.Globalization.CultureInfo.InvariantCulture)}.totpSecret";

    public async Task<bool> HasTwoFactorAsync(User user, CancellationToken cancellationToken) =>
        !string.IsNullOrEmpty(await secrets.GetAsync(TotpSecretName(user.Id), cancellationToken));

    /// <summary>Organizr lower-cases user names before any check (it only skips that for Emby backends, which HomePort doesn't have).</summary>
    public static string NormalizeUsername(string? username) => (username ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Checks a user name (or email) and password. Doesn't sign in: call <see cref="CompleteAsync"/> after any
    /// two-factor check. Every failure counts towards the lockout.
    /// </summary>
    public async Task<PasswordCheck> CheckPasswordAsync(HttpContext http, SigninSettings settings, string? username, string? password, CancellationToken cancellationToken)
    {
        var name = NormalizeUsername(username);
        var ip = ClientIp(http);
        if (throttle.IsLockedOut(ip, name, settings))
        {
            return PasswordCheck.LockedOut;
        }

        if (name.Length == 0 || string.IsNullOrEmpty(password))
        {
            return await FailAsync(ip, name, null, settings, cancellationToken);
        }

        var directory = await settingsStore.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (directory.UsedForSignIn && await ldap.SignInAsync(name, password, cancellationToken) is { } person)
        {
            var (user, created) = await FindOrCreateDirectoryUserAsync(name, password, person, cancellationToken);
            return user.Disabled
                ? await FailAsync(ip, name, user, settings, cancellationToken)
                : await AcceptAsync(new PasswordCheck(SignInStatus.Success, user, LdapMethod, created), cancellationToken);
        }

        // "external" with a working backend means the backend only; anything else checks local accounts.
        if (directory.UsedForSignIn && directory.Mode == LdapSettings.External)
        {
            return await FailAsync(ip, name, null, settings, cancellationToken);
        }

        var local = await FindUserAsync(name, cancellationToken);
        if (local is null)
        {
            LocalPasswords.SpendTimeAsIfVerifying(password);
            return await FailAsync(ip, name, null, settings, cancellationToken);
        }

        if (!LocalPasswords.Verify(local, password, out var needsRehash) || local.Disabled)
        {
            return await FailAsync(ip, name, local, settings, cancellationToken);
        }

        if (needsRehash)
        {
            local.PasswordHash = LocalPasswords.Hash(local, password);
        }

        return await AcceptAsync(new PasswordCheck(SignInStatus.Success, local, LocalMethod), cancellationToken);
    }

    /// <summary>
    /// Checks a TOTP code (or one of the recovery codes, which is then used up) for <paramref name="user"/>.
    /// A wrong code counts towards the lockout like a wrong password.
    /// </summary>
    public async Task<SignInStatus> CheckTwoFactorAsync(HttpContext http, SigninSettings settings, User user, string? code, CancellationToken cancellationToken)
    {
        var ip = ClientIp(http);
        if (throttle.IsLockedOut(ip, user.Username, settings))
        {
            return SignInStatus.LockedOut;
        }

        var secret = await secrets.GetAsync(TotpSecretName(user.Id), cancellationToken);
        if (!string.IsNullOrEmpty(secret) && Totp.Match(secret, code, time.GetUtcNow(), user.TotpLastStep) is { } step)
        {
            user.TotpLastStep = step;
            await db.SaveChangesAsync(cancellationToken);
            return SignInStatus.Success;
        }

        if (Totp.UseRecoveryCode(user.TotpRecoveryCodes, code) is { } remaining)
        {
            user.TotpRecoveryCodes = remaining;
            Audit(user, "signin.recovery-code", null);
            await db.SaveChangesAsync(cancellationToken);
            return SignInStatus.Success;
        }

        var status = (await FailAsync(ip, user.Username, user, settings, cancellationToken)).Status;
        return status == SignInStatus.LockedOut ? SignInStatus.LockedOut : SignInStatus.Failed;
    }

    /// <summary>
    /// Starts the session (remembered for <see cref="SigninSettings.RememberMeDays"/>, otherwise one day; new directory
    /// accounts are always remembered) and runs the signed-in hooks with the password, for SSO into other apps.
    /// </summary>
    public async Task CompleteAsync(HttpContext http, SigninSettings settings, PasswordCheck check, string password, bool remember, CancellationToken cancellationToken)
    {
        var user = check.User ?? throw new InvalidOperationException("Only a successful check can complete a sign-in.");
        var method = check.Method ?? LocalMethod;
        user.LastLogin = time.GetUtcNow().UtcDateTime;
        // A password sign-in also proves who is at the keyboard, so it lifts the lock screen.
        user.Locked = false;
        Audit(user, "signin.ok", $"method={method} ip={ClientIp(http)}");
        await db.SaveChangesAsync(cancellationToken);
        throttle.RecordSuccess(user.Username);

        var lifetime = remember || check.Created ? settings.RememberedLifetime : TimeSpan.FromDays(1);
        await Sessions.StartAsync(http, user, lifetime);
        await hooks.RunSignedInAsync(new SignInEvent(http, user, method, password, new Dictionary<string, string>()), cancellationToken);
        LogSignedIn(logger, user.Id, method);
    }

    private async Task<User?> FindUserAsync(string name, CancellationToken cancellationToken) =>
        await db.Users.FirstOrDefaultAsync(u => u.Username == name, cancellationToken)
        ?? await db.Users.Where(u => u.Email == name).OrderBy(u => u.Id).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The local account for someone the directory accepted: the existing one (whose local password is brought in line
    /// with the directory's, so <c>both</c> keeps working while the directory is down), or a new one in the default group.
    /// </summary>
    private async Task<(User User, bool Created)> FindOrCreateDirectoryUserAsync(string name, string password, LdapPerson person, CancellationToken cancellationToken)
    {
        if (await FindUserAsync(name, cancellationToken) is { } existing)
        {
            if (!LocalPasswords.Verify(existing, password, out var needsRehash) || needsRehash)
            {
                existing.PasswordHash = LocalPasswords.Hash(existing, password);
            }

            return (existing, false);
        }

        var defaultGroup = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var user = new User
        {
            Username = name,
            Email = string.IsNullOrWhiteSpace(person.Email) ? CompatKeys.RandomString(10) + "@placeholder.eml" : person.Email.Trim(),
            GroupId = defaultGroup,
            Created = time.GetUtcNow().UtcDateTime,
            AuthSource = LdapMethod,
        };
        user.PasswordHash = LocalPasswords.Hash(user, password);
        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        Audit(user, "user.create", "from the LDAP directory at sign-in");
        LogCreatedFromDirectory(logger, user.Id);
        return (user, true);
    }

    private async Task<PasswordCheck> AcceptAsync(PasswordCheck check, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        return check;
    }

    private async Task<PasswordCheck> FailAsync(string? ip, string name, User? user, SigninSettings settings, CancellationToken cancellationToken)
    {
        var lockedNow = throttle.RecordFailure(ip, name, settings);
        // Only name real accounts: a mistyped "user name" is sometimes a password.
        Audit(user, "signin.failed", $"ip={ip}");
        await db.SaveChangesAsync(cancellationToken);
        LogFailed(logger, user?.Id, ip);
        return lockedNow ? PasswordCheck.LockedOut : PasswordCheck.Failed;
    }

    private void Audit(User? user, string action, string? detail) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = user is { Id: > 0 } ? user.Id : null,
            Username = user?.Username,
            Action = action,
            Detail = detail,
        });

    internal static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    [LoggerMessage(EventId = 400, Level = LogLevel.Information, Message = "User {UserId} signed in ({Method})")]
    private static partial void LogSignedIn(ILogger logger, int userId, string method);

    [LoggerMessage(EventId = 401, Level = LogLevel.Information, Message = "Sign-in failed (user {UserId}) from {Ip}")]
    private static partial void LogFailed(ILogger logger, int? userId, string? ip);

    [LoggerMessage(EventId = 402, Level = LogLevel.Information, Message = "Created user {UserId} for a directory sign-in")]
    private static partial void LogCreatedFromDirectory(ILogger logger, int userId);
}
