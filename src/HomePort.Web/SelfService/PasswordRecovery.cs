using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SelfService;

/// <summary>Who a reset request is for, as far as email goes.</summary>
internal enum RecoveryKind
{
    /// <summary>A HomePort password, a usable email, not blocked: gets a reset link.</summary>
    Eligible,

    /// <summary>Disabled or locked: nothing is sent.</summary>
    Blocked,

    /// <summary>No email HomePort can send to: nothing is sent.</summary>
    NoEmail,

    /// <summary>The directory checks the password: told to reset it there.</summary>
    Directory,

    /// <summary>No HomePort password (single sign-on): told so.</summary>
    SingleSignOn,

    /// <summary>Admin or Co-Admin while <see cref="SelfServiceSettings.RecoveryForAdmins"/> is off: told to ask another admin.</summary>
    AdminAccount,
}

internal enum RecoveryRequestResult
{
    Queued,
    Missing,
    Unavailable,
    Limited,
}

internal enum ResetResult
{
    Changed,
    InvalidLink,
    TooShort,
    TooLong,
    Mismatch,
    Limited,
    CrossSite,
}

/// <summary>
/// "Forgot password?" for HomePort's own passwords. A request (user name, principal name or any of the account's email
/// addresses) always gets the same answer and is handled in the background (<see cref="MailOutbox"/>), lookup included,
/// so neither the answer nor its timing says whether the account exists. Email goes to the account's primary address
/// and every other one, as separate messages (<see cref="AccountMail"/>). An eligible account gets a single-use link
/// valid for 30 minutes (<see cref="AccountTokens"/>); directory and single sign-on accounts are told where to reset
/// their password instead. Using the link sets a new password under the usual rules, signs the account out everywhere
/// and keeps two-factor sign-in as it is. Requests are limited per address and per account, bad links per address, and
/// all of it is audited.
/// </summary>
internal static class PasswordRecovery
{
    public const string RequestAction = "user.recovery_request";
    public const string ResetAction = "user.password_reset";

    public const int RequestsPerAddress = 5;
    public const int EmailsPerAccount = 3;
    public const int BadLinksPerAddress = 10;

    /// <summary>The most accounts one request is handled for.</summary>
    public const int MatchLimit = 5;

    public static readonly TimeSpan AddressWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan AccountWindow = TimeSpan.FromHours(1);

    public const string ResetPath = "/signin/reset";

    /// <summary>Recovery is switched on and email can carry links.</summary>
    public static async Task<bool> IsAvailableAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        (await services.GetRequiredService<SettingsStore>().GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken)).RecoveryEnabled &&
        !await Auth.ShipDirectory.ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken) &&
        await services.GetRequiredService<Mailer>().CanSendLinksAsync(cancellationToken);

    /// <summary>
    /// Queues a reset for whatever account <paramref name="identifier"/> names. <see cref="RecoveryRequestResult.Queued"/>
    /// whether or not one does. Only too many requests from one address, or recovery being off, answer differently.
    /// </summary>
    public static async Task<RecoveryRequestResult> RequestAsync(HttpContext http, string? identifier)
    {
        identifier = identifier?.Trim();
        if (string.IsNullOrEmpty(identifier))
        {
            return RecoveryRequestResult.Missing;
        }

        var services = http.RequestServices;
        if (!await IsAvailableAsync(services, http.RequestAborted))
        {
            return RecoveryRequestResult.Unavailable;
        }

        var ip = PasswordSignIn.ClientIp(http);
        if (!services.GetRequiredService<RequestLimits>().TryHit($"recover-ip:{ip}", RequestsPerAddress, AddressWindow))
        {
            return RecoveryRequestResult.Limited;
        }

        if (identifier.Length <= PasswordSignIn.MaxNameLength)
        {
            services.GetRequiredService<MailOutbox>().TryQueue((provider, token) => ProcessAsync(provider, identifier, ip, token));
        }

        return RecoveryRequestResult.Queued;
    }

    /// <summary>What a request does, in the background: find the account(s), decide, email, audit.</summary>
    internal static async Task ProcessAsync(IServiceProvider services, string identifier, string? ip, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var mailer = services.GetRequiredService<Mailer>();
        var time = services.GetRequiredService<TimeProvider>();
        var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken);
        var linkBase = mailer.LinkBase(await mailer.GetSettingsAsync(cancellationToken));
        if (!settings.RecoveryEnabled || linkBase is null || await Auth.ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return;
        }

        // The user name, principal name or any of the account's addresses, compared like sign-in compares them. Imports can
        // repeat an address and any number of accounts may list the same other one, so a few accounts may match; each is
        // handled on its own, and its email goes to its own addresses, whatever was typed. The accounts the text names
        // (user name, principal name, primary address) come first, so ones that only list it can't crowd them out.
        var ids = await AccountLookup.HoldersAsync(db, identifier, MatchLimit, cancellationToken);
        ids.AddRange(await AccountLookup.ListingAsync(db, identifier, ids, MatchLimit - ids.Count, cancellationToken));
        var found = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && !u.IsLocalAccount).ToListAsync(cancellationToken);
        var users = found.OrderBy(u => ids.IndexOf(u.Id)).ToList();
        if (users.Count == 0)
        {
            Audit(db, time, null, RequestAction + ".refused", $"no account matched; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var signin = await store.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        var limits = services.GetRequiredService<RequestLimits>();
        foreach (var user in users)
        {
            if (!limits.TryHit($"recover-user:{user.Id.ToString(CultureInfo.InvariantCulture)}", EmailsPerAccount, AccountWindow))
            {
                Audit(db, time, user, RequestAction + ".refused", $"too many reset emails for this account in the last hour; ip={ip}");
                await db.SaveChangesAsync(cancellationToken);
                continue;
            }

            await HandleAsync(services, settings, ldap, signin, linkBase, user, ip, cancellationToken);
        }
    }

    private static async Task HandleAsync(
        IServiceProvider services, SelfServiceSettings settings, LdapSettings ldap, SigninSettings signin, Uri linkBase, User user, string? ip, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();

        // One write transaction, reading the account again: an edit that takes an address away either commits first (so it
        // isn't mailed) or afterwards (so it deletes the link saved here). Mail goes out once this has committed.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var id = user.Id;
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } current)
        {
            return;
        }

        user = current;
        var kind = await KindAsync(db, ldap, settings, user, cancellationToken);
        var addresses = MailAddresses.Of(user);
        var username = user.Username;
        var docks = await Dock.DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        Func<string, OutgoingMail>? notice = kind switch
        {
            RecoveryKind.Directory => to => SelfServiceEmails.ManagedElsewhere(to, username, directory: true, docks.Outside(DirectoryResetLink(signin, settings))),
            RecoveryKind.SingleSignOn => to => SelfServiceEmails.ManagedElsewhere(to, username, directory: false, docks.Outside(ExternalResetLink(signin))),
            RecoveryKind.AdminAccount => to => SelfServiceEmails.AdminNotByEmail(to, username),
            _ => null,
        };
        if (kind is RecoveryKind.Blocked or RecoveryKind.NoEmail)
        {
            Audit(db, time, user, RequestAction + ".refused", $"{(kind == RecoveryKind.Blocked ? "account disabled or locked" : "no email address HomePort can send to")}: nothing sent; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var sentTo = addresses.Count == 1 ? MailAddresses.Mask(addresses[0])
            : string.Create(CultureInfo.InvariantCulture, $"{MailAddresses.Mask(addresses[0])} and {addresses.Count - 1} more");
        if (notice is not null)
        {
            Audit(db, time, user, RequestAction + ".refused", $"{Describe(kind)}: told so by email to {sentTo}; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await SendAsync(services, user, addresses, notice, cancellationToken);
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        await AccountTokens.PurgeExpiredAsync(db, now, cancellationToken);
        // Only the newest link works.
        await db.AccountTokens.Where(t => t.UserId == user.Id && t.Purpose == AccountToken.ResetPurpose).ExecuteDeleteAsync(cancellationToken);
        var row = new AccountToken { Purpose = AccountToken.ResetPurpose, TokenHash = string.Empty, UserId = user.Id, Email = user.Email ?? string.Empty, SecurityStamp = user.SecurityStamp };
        var token = AccountTokens.Issue(db, row, now, AccountTokens.ResetLifetime);
        Audit(db, time, user, RequestAction, $"reset link emailed to {sentTo}; ip={ip}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var link = Mailer.Link(linkBase, $"{ResetPath.TrimStart('/')}?token={token}");
        // A link nobody received is withdrawn.
        await SendAsync(services, user, addresses, to => SelfServiceEmails.ResetLink(to, username, link), cancellationToken, unsent: row.Id);
    }

    /// <summary>
    /// Sends to each address, and audits what couldn't be sent. Never throws for a mail failure. When nothing at all was
    /// sent, the token <paramref name="unsent"/> is deleted.
    /// </summary>
    private static Task SendAsync(
        IServiceProvider services, User user, IReadOnlyList<string> addresses, Func<string, OutgoingMail> compose, CancellationToken cancellationToken, int? unsent = null) =>
        AccountMail.SendAsync(services, addresses, compose, async (provider, delivery, token) =>
        {
            if (delivery.Problem is not { } problem)
            {
                return;
            }

            var db = provider.GetRequiredService<HomePortDb>();
            Audit(db, provider.GetRequiredService<TimeProvider>(), user, RequestAction + ".error", problem);
            await db.SaveChangesAsync(token);
            if (delivery.Sent == 0 && unsent is { } id)
            {
                await db.AccountTokens.Where(t => t.Id == id).ExecuteDeleteAsync(token);
            }
        }, cancellationToken);

    public static async Task<RecoveryKind> KindAsync(HomePortDb db, LdapSettings ldap, SelfServiceSettings settings, User user, CancellationToken cancellationToken)
    {
        if (user.Disabled || user.Locked)
        {
            return RecoveryKind.Blocked;
        }

        if (MailAddresses.Of(user).Count == 0)
        {
            return RecoveryKind.NoEmail;
        }

        // An account HomePort keeps a password for (local, imported) may get one by email even if it has none yet.
        var offer = await PasswordChange.OfferAsync(db, user, ldap, cancellationToken);
        if (offer == PasswordChangeOffer.Directory)
        {
            return RecoveryKind.Directory;
        }

        if (offer == PasswordChangeOffer.NoPassword && !UserRules.HasHomePortPassword(user))
        {
            return RecoveryKind.SingleSignOn;
        }

        return user.GroupId <= GroupLevels.CoAdmin && !settings.RecoveryForAdmins ? RecoveryKind.AdminAccount : RecoveryKind.Eligible;
    }

    /// <summary>
    /// The account a reset link is for, while the link still works: unexpired and unused, recovery still on, the
    /// account still eligible, with the same primary email and security stamp as when the link was sent (a change of
    /// the other addresses deletes the link). Null otherwise.
    /// </summary>
    public static async Task<User?> CheckLinkAsync(IServiceProvider services, string? token, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (await AccountTokens.FindAsync(db, AccountToken.ResetPurpose, token, now, cancellationToken) is not { } row ||
            !await IsAvailableAsync(services, cancellationToken))
        {
            return null;
        }

        return await CheckRowAsync(services, row, cancellationToken);
    }

    /// <summary>
    /// What the page a reset link opens shows: the account while the link works, or null. Nothing is used up (mail scanners
    /// open links too), but a link that doesn't work counts toward the address's bad links and is audited, as on the form;
    /// past <see cref="BadLinksPerAddress"/>, <c>Limited</c> is true and nothing is looked up. Only a page load
    /// (<see cref="IsPageLoad"/>) looks the link up at all, so nothing can test links without being counted.
    /// </summary>
    public static async Task<(User? User, bool Limited)> OpenLinkAsync(HttpContext http, string? token)
    {
        if (string.IsNullOrEmpty(token) || !IsPageLoad(http.Request))
        {
            return (null, false);
        }

        var services = http.RequestServices;
        var limits = services.GetRequiredService<RequestLimits>();
        var ip = PasswordSignIn.ClientIp(http);
        if (limits.IsLimited(LinkLimitKey(ip), BadLinksPerAddress, AddressWindow))
        {
            return (null, true);
        }

        if (await CheckLinkAsync(services, token, http.RequestAborted) is { } user)
        {
            return (user, false);
        }

        await RejectLinkAsync(services, limits, ip, ResetAction + ".rejected", "reset link expired, used or unknown (opened)", http.RequestAborted);
        return (null, false);
    }

    /// <summary>
    /// Whether a GET is someone opening the page, not another site's image or frame pointed at it: those load from the
    /// visitor's own address, so counting them would let any website use up a visitor's bad links. Requests without fetch
    /// metadata (scripts, older browsers) count.
    /// </summary>
    internal static bool IsPageLoad(HttpRequest request) =>
        request.Headers["Sec-Fetch-Dest"].ToString() is "" or "document";

    /// <summary>The key every emailed link (reset and registration) counts its failures under.</summary>
    internal static string LinkLimitKey(string? ip) => $"link-ip:{ip}";

    /// <summary>Counts a link that didn't work against the address and audits it.</summary>
    internal static async Task RejectLinkAsync(IServiceProvider services, RequestLimits limits, string? ip, string action, string what, CancellationToken cancellationToken)
    {
        limits.Hit(LinkLimitKey(ip));
        var db = services.GetRequiredService<HomePortDb>();
        Audit(db, services.GetRequiredService<TimeProvider>(), null, action, $"{what}; ip={ip}");
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<User?> CheckRowAsync(IServiceProvider services, AccountToken row, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == row.UserId, cancellationToken);
        if (user is null || user.SecurityStamp != row.SecurityStamp || !UserRules.SameIdentifier(user.Email ?? string.Empty, row.Email))
        {
            return null;
        }

        var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken);
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        return await KindAsync(db, ldap, settings, user, cancellationToken) == RecoveryKind.Eligible ? user : null;
    }

    /// <summary>Sets the new password with a reset link. Only from HomePort's own page (the form also carries an antiforgery token).</summary>
    public static async Task<ResetResult> ResetAsync(HttpContext http, string? token, string? next, string? confirm)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return ResetResult.CrossSite;
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var limits = services.GetRequiredService<RequestLimits>();
        var ip = PasswordSignIn.ClientIp(http);
        var limitKey = LinkLimitKey(ip);
        if (limits.IsLimited(limitKey, BadLinksPerAddress, AddressWindow))
        {
            return ResetResult.Limited;
        }

        if (await CheckLinkAsync(services, token, cancellationToken) is null)
        {
            limits.Hit(limitKey);
            Audit(db, time, null, ResetAction + ".rejected", $"reset link expired, used or unknown; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            return ResetResult.InvalidLink;
        }

        switch (PasswordChange.NewPasswordProblem(next, confirm))
        {
            case PasswordChangeResult.TooShort:
                return ResetResult.TooShort;
            case PasswordChangeResult.TooLong:
                return ResetResult.TooLong;
            case PasswordChangeResult.Mismatch:
                return ResetResult.Mismatch;
        }

        // One write transaction (BEGIN IMMEDIATE): the link is checked again, used up and the password set together, so
        // two submissions racing can't both use it, and a change to the account meanwhile voids it.
        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var row = await AccountTokens.FindAsync(db, AccountToken.ResetPurpose, token, now, cancellationToken);
        var user = row is null ? null : await CheckRowAsync(services, row, cancellationToken);
        if (row is null || user is null || !await AccountTokens.ConsumeAsync(db, row, cancellationToken))
        {
            return ResetResult.InvalidLink;
        }

        var hash = UserRules.HashPassword(user, next!);
        var written = await db.Users.Where(u => u.Id == user.Id && u.SecurityStamp == row.SecurityStamp)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, hash).SetProperty(x => x.PasswordFromDirectory, false), cancellationToken);
        if (written != 1)
        {
            return ResetResult.InvalidLink;
        }

        // Rotates the security stamp too, so pending two-factor challenges and any other link end. Two-factor sign-in stays on.
        var ended = await UserRules.RevokeSessionsAsync(db, user.Id, now, cancellationToken);
        await db.AccountTokens.Where(t => t.UserId == user.Id && t.Purpose == AccountToken.ResetPurpose).ExecuteDeleteAsync(cancellationToken);
        Audit(db, time, user, ResetAction,
            $"{Admin.AdminAudit.Describe("User", user.Id, user.Username, ["password"])}; reset with an emailed link; {ended.ToString(CultureInfo.InvariantCulture)} session(s) signed out; ip={ip}");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        services.GetRequiredService<SignInThrottle>().RecordSuccess(SignInThrottle.AccountKey(user.Id));
        var addresses = MailAddresses.Of(user);
        services.GetRequiredService<MailOutbox>().TryQueue((provider, ct) => SendAsync(provider, user, addresses, to => SelfServiceEmails.PasswordChanged(to, user.Username), ct));
        return ResetResult.Changed;
    }

    /// <summary>The sign-in page's external "Forgot password?" link (<c>loginResetUrl</c>), when it's an http(s) address.</summary>
    public static string? ExternalResetLink(SigninSettings signin) =>
        Uri.TryCreate(signin.ResetUrl?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : null;

    /// <summary>
    /// Where a directory account resets its password: the sign-in page's <c>loginResetUrl</c> when set, else the password
    /// portal's "Forgot password?" page (<see cref="PasswordPortalSettings.ForgotLink"/>), else null.
    /// </summary>
    public static string? DirectoryResetLink(SigninSettings signin, SelfServiceSettings settings) =>
        ExternalResetLink(signin) ?? settings.PasswordPortal.ForgotLink;

    private static string Describe(RecoveryKind kind) => kind switch
    {
        RecoveryKind.Directory => "directory account",
        RecoveryKind.SingleSignOn => "single sign-on account without a HomePort password",
        _ => "Admin or Co-Admin account, not reset by email",
    };

    private static void Audit(HomePortDb db, TimeProvider time, User? user, string action, string detail) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = user?.Id,
            Username = user?.Username,
            Action = action,
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
        });
}
