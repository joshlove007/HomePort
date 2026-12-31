using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Invites;

internal enum RedeemResult
{
    Created,
    NotOffered,
    CrossSite,
    Limited,
    InvalidCode,
    BadUsername,
    UsernameTaken,
    BadEmail,
    EmailTaken,
    TooShort,
    TooLong,
    Mismatch,
}

/// <summary>What someone asks for when making an invite. Nulls take the settings' defaults.</summary>
internal sealed record InviteRequest(string? Name, string? Email, int? GroupId, int? ExpiryDays, int? MaxUses, bool SendEmail);

internal sealed record RedeemForm(string? Code, string? Username, string? Email, string? Password, string? Confirm);

/// <summary>A new invite and its code, which is shown (or emailed) this once and never stored.</summary>
internal sealed record NewInvite(Invite Invite, string Code, OutgoingMail? Mail);

/// <summary>
/// The Invites plugin. Admins (and whoever <see cref="InvitesSettings.ManageGroupId"/> lets in) make codes: 12 random
/// characters (60 bits), shown once, stored only as a SHA-256 hash, for one or more uses until they expire, each for a
/// group below Co-Admin. Redeeming one creates a local account under the self-registration rules (names, addresses and
/// directory names must be free; the name and email aren't trusted for single sign-on matching) in the invite's group.
/// Attempts are limited per address and audited. Organizr's Plex, Emby, Komga and Nextcloud provisioning is Later.
/// </summary>
internal static class InviteRules
{
    public const string RedeemPath = "/signin/invite";
    public const int CodeLength = 12;
    public const int NameLimit = 100;
    public const int AttemptsPerAddress = 20;
    public const int CreatesPerHour = 30;

    public static readonly TimeSpan AddressWindow = TimeSpan.FromHours(1);

    // No 0/O or 1/I: codes get read out and typed.
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string NewCode() => Format(new string(RandomNumberGenerator.GetItems<char>(Alphabet, CodeLength)));

    /// <summary>The address that opens the redemption page with <paramref name="code"/> filled in.</summary>
    public static string LinkFor(Uri linkBase, string code) => Mailer.Link(linkBase, $"{RedeemPath.TrimStart('/')}?code={Uri.EscapeDataString(code)}");

    /// <summary><c>ABCD-EFGH-JKLM</c>: groups of four, as people read them.</summary>
    public static string Format(string code)
    {
        var normalized = Invite.Normalize(code);
        return string.Join('-', normalized.Chunk(4).Select(chunk => new string(chunk)));
    }

    public static async Task<InvitesSettings> ReadSettingsAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<InvitesSettings>(InvitesSettings.Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new InvitesSettings();
        }
    }

    /// <summary>The plugin is on and the caller may make invites (never a guest, whatever the setting says).</summary>
    public static bool CanManage(InvitesSettings settings, CurrentUser caller) =>
        settings.Enabled && caller.GroupId != GroupLevels.Guest && caller.Meets(settings.ManageGroupId);

    /// <summary>Co-Admins and Admins see and delete every invite and have no limit.</summary>
    public static bool IsSupervisor(CurrentUser caller) => caller.Meets(GroupLevels.CoAdmin);

    public static IQueryable<Invite> Visible(HomePortDb db, CurrentUser caller) =>
        IsSupervisor(caller) ? db.Invites : db.Invites.Where(i => i.CreatedByUserId != null && i.CreatedByUserId == caller.Id);

    /// <summary>Groups an invite from <paramref name="caller"/> may be for: below Co-Admin, not Guest, and never above the caller's own.</summary>
    public static async Task<List<Group>> GroupChoicesAsync(HomePortDb db, CurrentUser caller, CancellationToken cancellationToken)
    {
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        return groups.Where(g => SelfServiceSettings.IsAllowedGroup(g.Id) && (IsSupervisor(caller) || g.Id >= caller.GroupId)).ToList();
    }

    /// <summary>The group the settings offer first, when it's one invites may be for.</summary>
    public static async Task<int?> DefaultGroupAsync(HomePortDb db, InvitesSettings settings, CancellationToken cancellationToken)
    {
        var id = settings.DefaultGroupId ?? await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken);
        return id is { } groupId && SelfServiceSettings.IsAllowedGroup(groupId) && await db.Groups.AnyAsync(g => g.Id == groupId, cancellationToken)
            ? groupId
            : null;
    }

    /// <summary>
    /// Makes an invite for <paramref name="caller"/>. Run it inside a write transaction; queue <see cref="NewInvite.Mail"/>
    /// (<see cref="QueueMail"/>) only once that committed.
    /// </summary>
    public static async Task<(NewInvite? Created, AdminError? Error)> CreateAsync(
        IServiceProvider services, CurrentUser caller, InviteRequest request, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var settings = await ReadSettingsAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        if (!CanManage(settings, caller))
        {
            return (null, AdminError.NotAuthorized);
        }

        if (await Auth.ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken))
        {
            return (null, Auth.ShipDirectory.ShipMode.AddInShip);
        }

        var name = request.Name?.Trim();
        if (name is { Length: > NameLimit })
        {
            return (null, AdminError.OverLimit(NameLimit));
        }

        if (name is not null && name.Any(char.IsControl))
        {
            return (null, AdminError.Invalid("Name"));
        }

        var email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
        if (email is not null && (!MailAddresses.IsUsable(email) || email.Length > UserRules.EmailLimit))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter a valid email address, or none"));
        }

        var choices = await GroupChoicesAsync(db, caller, cancellationToken);
        var groupId = request.GroupId ?? await DefaultGroupAsync(db, settings, cancellationToken);
        var group = choices.Find(g => g.Id == groupId);
        if (group is null)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose a group below Co-Admin for the new account"));
        }

        var days = request.ExpiryDays ?? settings.ExpiryDays;
        if (days is < 1 or > InvitesSettings.MaxExpiryDays)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, $"An invite lasts 1 to {InvitesSettings.MaxExpiryDays} days"));
        }

        var uses = request.MaxUses ?? 1;
        if (uses is < 1 or > InvitesSettings.MaxUsesLimit)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, $"An invite can be used 1 to {InvitesSettings.MaxUsesLimit} times"));
        }

        // Every account an invite makes gets its address, and an address belongs to one account.
        if (email is not null && uses > 1)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "An invite for an email address works once. Leave the address out to let it make more accounts"));
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (!IsSupervisor(caller) && settings.MaximumInvites > 0 &&
            await db.Invites.CountAsync(i => i.CreatedByUserId == caller.Id && i.UseCount < i.MaxUses && (i.Expires == null || i.Expires > now), cancellationToken) >= settings.MaximumInvites)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, $"You can have {settings.MaximumInvites} unused invites at a time"));
        }

        var mailer = services.GetRequiredService<Mailer>();
        Uri? linkBase = null;
        if (request.SendEmail)
        {
            if (email is null)
            {
                return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter the email address to send the invite to"));
            }

            linkBase = mailer.LinkBase(await mailer.GetSettingsAsync(cancellationToken));
            if (linkBase is null || !await mailer.CanSendLinksAsync(cancellationToken))
            {
                return (null, new AdminError(StatusCodes.Status409Conflict, "Email isn't set up, so the invite can't be sent. Copy the code instead"));
            }
        }

        // Counted once the request is valid, so a typo doesn't use up anyone's hour.
        if (!services.GetRequiredService<RequestLimits>().TryHit($"invite-create:{caller.Id ?? 0}", CreatesPerHour, AddressWindow))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of invites in one hour. Try again later"));
        }

        var code = NewCode();
        var invite = new Invite
        {
            CodeHash = Invite.HashOf(code),
            Name = string.IsNullOrEmpty(name) ? null : name,
            Email = email,
            GroupId = group.Id,
            MaxUses = uses,
            Created = now,
            Expires = now.AddDays(days),
            CreatedByUserId = caller.Id,
            CreatedByName = caller.Username,
        };
        db.Invites.Add(invite);
        await db.SaveChangesAsync(cancellationToken);
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"Invite {invite.Id}{(invite.Name is null ? string.Empty : $" '{invite.Name}'")}: group {group.Name}, {uses} use(s), expires {invite.Expires:yyyy-MM-dd}");
        AdminAudit.Add(db, caller, time, "invite.create", email is null ? detail : $"{detail}, {(request.SendEmail ? "emailed to" : "for")} {MailAddresses.Mask(email)}");
        await db.SaveChangesAsync(cancellationToken);
        var mail = request.SendEmail && linkBase is not null
            ? InviteEmails.Invitation(email!, invite.Name, caller.Username ?? "An administrator", linkBase, code, invite.Expires!.Value)
            : null;
        return (new NewInvite(invite, code, mail), null);
    }

    public static void QueueMail(IServiceProvider services, OutgoingMail? mail)
    {
        if (mail is not null)
        {
            services.GetRequiredService<MailOutbox>().TryQueue((provider, ct) => SendAsync(provider, mail, ct));
        }
    }

    /// <summary>Deletes <paramref name="invite"/> when <paramref name="caller"/> may: supervisors always, its maker when the settings allow.</summary>
    public static async Task<AdminError?> DeleteAsync(
        HomePortDb db, InvitesSettings settings, CurrentUser caller, TimeProvider time, Invite invite, CancellationToken cancellationToken)
    {
        if (!CanManage(settings, caller))
        {
            return AdminError.NotAuthorized;
        }

        if (!IsSupervisor(caller) && !(settings.AllowDelete && invite.CreatedByUserId is not null && invite.CreatedByUserId == caller.Id))
        {
            return new AdminError(StatusCodes.Status403Forbidden, "You can't delete this invite");
        }

        db.Invites.Remove(invite);
        AdminAudit.Add(db, caller, time, "invite.delete", string.Create(CultureInfo.InvariantCulture,
            $"Invite {invite.Id}{(invite.Name is null ? string.Empty : $" '{invite.Name}'")}, used {invite.UseCount} of {invite.MaxUses}"));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The usable invite <paramref name="code"/> names, or null (unknown, used up or expired).</summary>
    public static async Task<Invite?> FindUsableAsync(HomePortDb db, string? code, DateTime now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 64 || Invite.Normalize(code).Length is < 6 or > 32)
        {
            return null;
        }

        var hash = Invite.HashOf(code);
        var invite = await db.Invites.FirstOrDefaultAsync(i => i.CodeHash == hash, cancellationToken);
        return invite is null || invite.IsUsedUp || invite.IsExpired(now) || !SelfServiceSettings.IsAllowedGroup(invite.GroupId) ? null : invite;
    }

    /// <summary>Whether a redemption may be tried at all: the plugin is on and accounts it creates could sign in.</summary>
    public static async Task<bool> IsOfferedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        return (await ReadSettingsAsync(store, cancellationToken)).Enabled &&
               !await Auth.ShipDirectory.ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken) &&
               (await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Mode != LdapSettings.External;
    }

    /// <summary>Checks a code for the redemption page (counts towards the address's attempts).</summary>
    public static async Task<(RedeemResult Result, Invite? Invite)> CheckAsync(HttpContext http, string? code)
    {
        var services = http.RequestServices;
        if (!await IsOfferedAsync(services, http.RequestAborted))
        {
            return (RedeemResult.NotOffered, null);
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit(LimitKey(http), AttemptsPerAddress, AddressWindow))
        {
            return (RedeemResult.Limited, null);
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var db = services.GetRequiredService<HomePortDb>();
        var invite = await FindUsableAsync(db, code, now, http.RequestAborted);
        if (invite is null)
        {
            // Never the code: it may be someone's real one, mistyped. The address limit above bounds these entries.
            Audit(db, now, null, "invite.redeem-rejected", $"unknown, used up or expired code checked; ip={PasswordSignIn.ClientIp(http)}");
            await db.SaveChangesAsync(http.RequestAborted);
            return (RedeemResult.InvalidCode, null);
        }

        return (RedeemResult.Created, invite);
    }

    /// <summary>Creates the account an invite is for. <paramref name="checkOrigin"/> is off for the compat route, which has its own check.</summary>
    public static async Task<(RedeemResult Result, User? User)> RedeemAsync(HttpContext http, RedeemForm form, bool checkOrigin = true)
    {
        if (checkOrigin && !CompatFormKey.IsSameOrigin(http.Request))
        {
            return (RedeemResult.CrossSite, null);
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        if (!await IsOfferedAsync(services, cancellationToken))
        {
            return (RedeemResult.NotOffered, null);
        }

        var ip = PasswordSignIn.ClientIp(http);
        if (!services.GetRequiredService<RequestLimits>().TryHit(LimitKey(http), AttemptsPerAddress, AddressWindow))
        {
            return (RedeemResult.Limited, null);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow().UtcDateTime;
        var username = form.Username?.Trim() ?? string.Empty;
        if (!UserRules.IsAllowedUsername(username))
        {
            return (RedeemResult.BadUsername, null);
        }

        switch (PasswordChange.NewPasswordProblem(form.Password, form.Confirm))
        {
            case PasswordChangeResult.TooShort:
                return (RedeemResult.TooShort, null);
            case PasswordChangeResult.TooLong:
                return (RedeemResult.TooLong, null);
            case PasswordChangeResult.Mismatch:
                return (RedeemResult.Mismatch, null);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var invite = await FindUsableAsync(db, form.Code, now, cancellationToken);
        if (invite is null || !await db.Groups.AnyAsync(g => g.Id == invite.GroupId, cancellationToken))
        {
            Audit(db, now, null, "invite.redeem-rejected", $"unknown, used up or expired code; ip={ip}");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (RedeemResult.InvalidCode, null);
        }

        // An invite for an address makes the account with that address. Without one it's the person's choice, as when an
        // Admin adds an account.
        var email = invite.Email ?? (string.IsNullOrWhiteSpace(form.Email) ? null : form.Email.Trim());
        if (email is not null && (!MailAddresses.IsUsable(email) || email.Length > UserRules.EmailLimit))
        {
            return (RedeemResult.BadEmail, null);
        }

        if (await Registration.UsernameTakenAsync(db, username, cancellationToken))
        {
            return (RedeemResult.UsernameTaken, null);
        }

        if (email is not null && await UserRules.CheckEmailAsync(db, email, 0, cancellationToken) is not null)
        {
            return (RedeemResult.EmailTaken, null);
        }

        var user = Registration.NewUser(username, email, UserRules.HashPassword(new User { Username = username }, form.Password!), invite.GroupId, now);
        db.Users.Add(user);
        invite.UseCount++;
        invite.LastUsed = now;
        invite.LastUsedBy = username;
        await db.SaveChangesAsync(cancellationToken);
        Audit(db, now, user, "invite.redeem", string.Create(CultureInfo.InvariantCulture,
            $"{AdminAudit.Describe("User", user.Id, user.Username)} created with invite {invite.Id} ({invite.UseCount} of {invite.MaxUses} used){AdminAudit.InGroup(user.GroupId)}; ip={ip}"));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (RedeemResult.Created, user);
    }

    private static string LimitKey(HttpContext http) => $"invite-ip:{PasswordSignIn.ClientIp(http)}";

    private static async Task SendAsync(IServiceProvider services, OutgoingMail mail, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<Mailer>().SendAsync(mail, cancellationToken);
        }
        catch (MailException exception)
        {
            var db = services.GetRequiredService<HomePortDb>();
            Audit(db, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, null, "invite.email-error", exception.Message);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static void Audit(HomePortDb db, DateTime now, User? user, string action, string detail) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = now,
            UserId = user?.Id,
            Username = user?.Username,
            Action = action,
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
        });
}
