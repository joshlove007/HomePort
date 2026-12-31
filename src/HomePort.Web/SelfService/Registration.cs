using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SelfService;

internal enum RegistrationResult
{
    Created,
    CheckEmail,
    NotOffered,
    CrossSite,
    Limited,
    WrongPassword,
    BadUsername,
    UsernameTaken,
    BadEmail,
    EmailTaken,
    TooShort,
    TooLong,
    Mismatch,
    InvalidLink,
}

internal sealed record RegistrationForm(string? Username, string? Email, string? Password, string? Confirm, string? RegistrationPassword);

/// <summary>Whether people can register right now, and what the form asks for.</summary>
internal sealed record RegistrationState(bool Open, bool NeedsPassword, bool VerifiesEmail, int? GroupId);

/// <summary>
/// Self-registration (off by default). New accounts are ordinary local accounts in the chosen group (never Admin,
/// Co-Admin or Guest) with <see cref="User.AuthSource"/> <see cref="AuthSource"/>. Their name and email are never
/// trusted for single sign-on matching, and a directory sign-in never takes one over unless an admin links it. With
/// email confirmation on (the default) nothing is created until the owner of the address opens the emailed link, so
/// nobody can hold a name or address they don't own. Attempts are limited per address and audited.
/// </summary>
internal static partial class Registration
{
    public const string AuthSource = "register";
    public const string Action = "user.register";
    public const string RegisterPath = "/signin/register";
    public const string ConfirmPath = "/signin/register/confirm";

    public const int AttemptsPerAddress = 10;
    public static readonly TimeSpan AddressWindow = TimeSpan.FromHours(1);

    public static async Task<RegistrationState> StateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken);
        // While HomePort follows SHIP, people are added there.
        if (!settings.RegistrationOn || await Auth.ShipDirectory.ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken))
        {
            return new RegistrationState(false, false, false, null);
        }

        var needsPassword = settings.Registration == SelfServiceSettings.RegistrationPassword;
        var group = await GroupAsync(services.GetRequiredService<HomePortDb>(), settings, cancellationToken);
        // Directory-only sign-in would lock every new account out; a password mode without a password can't be met.
        var open = group is not null &&
                   (await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Mode != LdapSettings.External &&
                   (!needsPassword || await services.GetRequiredService<SecretStore>().ExistsAsync(SelfServiceSettings.RegistrationPasswordSecret, cancellationToken)) &&
                   (!settings.RegistrationVerifyEmail || await services.GetRequiredService<Mailer>().CanSendLinksAsync(cancellationToken));
        return new RegistrationState(open, needsPassword, settings.RegistrationVerifyEmail, group);
    }

    /// <summary>The group new accounts join, or null when it isn't one people may register into (or no longer exists).</summary>
    public static async Task<int?> GroupAsync(HomePortDb db, SelfServiceSettings settings, CancellationToken cancellationToken)
    {
        var id = settings.RegistrationGroupId
                 ?? await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken);
        return id is { } groupId && SelfServiceSettings.IsAllowedGroup(groupId) && await db.Groups.AnyAsync(g => g.Id == groupId, cancellationToken)
            ? groupId
            : null;
    }

    public static async Task<RegistrationResult> RegisterAsync(HttpContext http, RegistrationForm form)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return RegistrationResult.CrossSite;
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var state = await StateAsync(services, cancellationToken);
        if (!state.Open || state.GroupId is not { } groupId)
        {
            return RegistrationResult.NotOffered;
        }

        var ip = PasswordSignIn.ClientIp(http);
        if (!services.GetRequiredService<RequestLimits>().TryHit($"register-ip:{ip}", AttemptsPerAddress, AddressWindow))
        {
            return RegistrationResult.Limited;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        if (state.NeedsPassword && !await RegistrationPasswordMatchesAsync(services, form.RegistrationPassword, cancellationToken))
        {
            Audit(db, time, null, Action + ".rejected", $"wrong registration password; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            return RegistrationResult.WrongPassword;
        }

        var username = form.Username?.Trim() ?? string.Empty;
        var email = form.Email?.Trim() ?? string.Empty;
        if (!IsAllowedUsername(username))
        {
            return RegistrationResult.BadUsername;
        }

        if (!MailAddresses.IsUsable(email) || email.Length > UserRules.EmailLimit)
        {
            return RegistrationResult.BadEmail;
        }

        switch (PasswordChange.NewPasswordProblem(form.Password, form.Confirm))
        {
            case PasswordChangeResult.TooShort:
                return RegistrationResult.TooShort;
            case PasswordChangeResult.TooLong:
                return RegistrationResult.TooLong;
            case PasswordChangeResult.Mismatch:
                return RegistrationResult.Mismatch;
        }

        var hash = UserRules.HashPassword(new User { Username = username }, form.Password!);
        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await UsernameTakenAsync(db, username, cancellationToken))
        {
            return RegistrationResult.UsernameTaken;
        }

        var emailTaken = await UserRules.CheckEmailAsync(db, email, 0, cancellationToken) is not null;
        if (!state.VerifiesEmail)
        {
            if (emailTaken)
            {
                return RegistrationResult.EmailTaken;
            }

            var user = NewUser(username, email, hash, groupId, now);
            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);
            Audit(db, time, user, Action, $"{Admin.AdminAudit.Describe("User", user.Id, user.Username)} registered ({Mode(state)}); ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return RegistrationResult.Created;
        }

        // From here on the answer is "check your email" whatever happens, so the form doesn't tell anyone which
        // addresses have accounts; the address's owner finds out by email.
        var mailer = services.GetRequiredService<Mailer>();
        if (mailer.LinkBase(await mailer.GetSettingsAsync(cancellationToken)) is not { } linkBase)
        {
            return RegistrationResult.NotOffered;
        }

        OutgoingMail mail;
        if (emailTaken)
        {
            Audit(db, time, null, Action + ".collision", $"'{username}' asked for with an email that already has an account; told by email to {MailAddresses.Mask(email)}; ip={ip}");
            mail = SelfServiceEmails.AlreadyRegistered(email, Mailer.Link(linkBase, AuthSetup.SignInPath.TrimStart('/')));
        }
        else
        {
            await AccountTokens.PurgeExpiredAsync(db, now, cancellationToken);
            var row = new AccountToken { Purpose = AccountToken.RegisterPurpose, TokenHash = string.Empty, Email = email, Username = username, PasswordHash = hash };
            var token = AccountTokens.Issue(db, row, now, AccountTokens.RegisterLifetime);
            Audit(db, time, null, Action + ".pending", $"'{username}' waits for its email to be confirmed ({MailAddresses.Mask(email)}); ip={ip}");
            mail = SelfServiceEmails.ConfirmRegistration(email, username, Mailer.Link(linkBase, $"{ConfirmPath.TrimStart('/')}?token={token}"));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        services.GetRequiredService<MailOutbox>().TryQueue((provider, ct) => SendAsync(provider, mail, ct));
        return RegistrationResult.CheckEmail;
    }

    /// <summary>The user name a confirmation link would create, while the link works and registration is open.</summary>
    public static async Task<string?> PendingUsernameAsync(IServiceProvider services, string? token, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return (await StateAsync(services, cancellationToken)).Open &&
               await AccountTokens.FindAsync(services.GetRequiredService<HomePortDb>(), AccountToken.RegisterPurpose, token, now, cancellationToken) is { } row
            ? row.Username
            : null;
    }

    /// <summary>
    /// What the page a confirmation link opens shows: the user name while the link works and registration is open, or
    /// null. Nothing is created or used up (mail scanners open links too), but a link that doesn't work counts toward the
    /// address's bad links and is audited, as on the form; past the limit, <c>Limited</c> is true. Only a page load
    /// (<see cref="PasswordRecovery.IsPageLoad"/>) looks the link up at all.
    /// </summary>
    public static async Task<(string? Username, bool Limited)> OpenLinkAsync(HttpContext http, string? token)
    {
        if (string.IsNullOrEmpty(token) || !PasswordRecovery.IsPageLoad(http.Request))
        {
            return (null, false);
        }

        var services = http.RequestServices;
        var limits = services.GetRequiredService<RequestLimits>();
        var ip = PasswordSignIn.ClientIp(http);
        if (limits.IsLimited(PasswordRecovery.LinkLimitKey(ip), PasswordRecovery.BadLinksPerAddress, PasswordRecovery.AddressWindow))
        {
            return (null, true);
        }

        if (!(await StateAsync(services, http.RequestAborted)).Open)
        {
            return (null, false);
        }

        if (await PendingUsernameAsync(services, token, http.RequestAborted) is { } username)
        {
            return (username, false);
        }

        await PasswordRecovery.RejectLinkAsync(services, limits, ip, Action + ".rejected", "confirmation link expired, used or unknown (opened)", http.RequestAborted);
        return (null, false);
    }

    /// <summary>Creates the account a confirmation link was sent for. The link works once.</summary>
    public static async Task<RegistrationResult> ConfirmAsync(HttpContext http, string? token)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return RegistrationResult.CrossSite;
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var limits = services.GetRequiredService<RequestLimits>();
        var ip = PasswordSignIn.ClientIp(http);
        var limitKey = PasswordRecovery.LinkLimitKey(ip);
        if (limits.IsLimited(limitKey, PasswordRecovery.BadLinksPerAddress, PasswordRecovery.AddressWindow))
        {
            return RegistrationResult.Limited;
        }

        var state = await StateAsync(services, cancellationToken);
        if (!state.Open || state.GroupId is not { } groupId)
        {
            return RegistrationResult.NotOffered;
        }

        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await AccountTokens.FindAsync(db, AccountToken.RegisterPurpose, token, now, cancellationToken);
        if (row is null || !await AccountTokens.ConsumeAsync(db, row, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            limits.Hit(limitKey);
            Audit(db, time, null, Action + ".rejected", $"confirmation link expired, used or unknown; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            return RegistrationResult.InvalidLink;
        }

        // Someone may have taken the name or address since; the link is used up either way.
        var result = await UsernameTakenAsync(db, row.Username!, cancellationToken) ? RegistrationResult.UsernameTaken
            : await UserRules.CheckEmailAsync(db, row.Email, 0, cancellationToken) is not null ? RegistrationResult.EmailTaken
            : RegistrationResult.Created;
        if (result == RegistrationResult.Created)
        {
            var user = NewUser(row.Username!, row.Email, row.PasswordHash!, groupId, now);
            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);
            Audit(db, time, user, Action, $"{Admin.AdminAudit.Describe("User", user.Id, user.Username)} registered ({Mode(state)}, email confirmed); ip={ip}");
        }
        else
        {
            Audit(db, time, null, Action + ".collision", $"'{row.Username}' was taken before its email was confirmed; ip={ip}");
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// 2 to 50 letters, digits, dots, dashes and underscores, starting with a letter or digit: nothing that looks like
    /// an email address (so it can't pose as someone else's) and not <c>guest</c>, the name forward auth gives guests.
    /// </summary>
    public static bool IsAllowedUsername(string username) =>
        username.Length <= UserRules.UsernameLimit && UsernamePattern().IsMatch(username) &&
        !username.Equals("guest", StringComparison.OrdinalIgnoreCase);

    /// <summary>Used as anyone's user name or email, or as a directory name linked to an account.</summary>
    internal static async Task<bool> UsernameTakenAsync(HomePortDb db, string username, CancellationToken cancellationToken)
    {
        if (await UserRules.CheckUsernameAsync(db, username, 0, cancellationToken) is not null)
        {
            return true;
        }

        var subject = DirectoryIdentity.Subject(DirectoryIdentity.NormalizeName(username));
        return await db.ExternalLogins.AnyAsync(l => l.Provider == DirectoryIdentity.Provider && l.Subject == subject, cancellationToken);
    }

    private static async Task<bool> RegistrationPasswordMatchesAsync(IServiceProvider services, string? submitted, CancellationToken cancellationToken)
    {
        var stored = await services.GetRequiredService<SecretStore>().GetAsync(SelfServiceSettings.RegistrationPasswordSecret, cancellationToken);
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(submitted) || submitted.Length > PasswordSignIn.MaxPasswordLength)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(stored)), SHA256.HashData(Encoding.UTF8.GetBytes(submitted)));
    }

    internal static User NewUser(string username, string email, string passwordHash, int groupId, DateTime now) => new()
    {
        Username = username,
        Email = email,
        PasswordHash = passwordHash,
        PasswordFromDirectory = false,
        GroupId = groupId,
        Image = UserRules.GravatarUrl(email),
        Created = now,
        AuthSource = AuthSource,
        IdentifiersTrusted = false,
    };

    private static async Task SendAsync(IServiceProvider services, OutgoingMail mail, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<Mailer>().SendAsync(mail, cancellationToken);
        }
        catch (MailException exception)
        {
            var db = services.GetRequiredService<HomePortDb>();
            Audit(db, services.GetRequiredService<TimeProvider>(), null, Action + ".error", exception.Message);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static string Mode(RegistrationState state) => state.NeedsPassword ? "with the registration password" : "open registration";

    private static void Audit(HomePortDb db, TimeProvider time, User? user, string action, string detail) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = user?.Id,
            Username = user?.Username,
            Action = action,
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
        });

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{1,49}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();
}
