using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;

namespace HomePort.Web.Auth;

/// <summary>
/// A new set of recovery codes for an account that has two-factor sign-in, from Account > Security or, for the Local account,
/// its own page. Whoever asks has confirmed it's them (<see cref="Oidc.SignInProof"/>), never with a recovery code: one that
/// was found would be worth ten new ones.
/// </summary>
internal static class RecoveryCodes
{
    /// <summary>Raises an alert for an Admin or Co-Admin.</summary>
    public const string RenewedAction = "user.2fa.codes";

    /// <summary>How many are left, for the owner and on the Local account's page, which only Admins see.</summary>
    public static string LeftWords(int left) => left switch
    {
        0 => "No recovery codes left.",
        1 => "1 recovery code left.",
        _ => $"{left.ToString(System.Globalization.CultureInfo.InvariantCulture)} recovery codes left.",
    };

    /// <summary>
    /// Replaces them, so the old ones stop working when the caller's write transaction commits, and emails the owner then.
    /// The codes aren't stored: what's returned is the only chance to show them.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RenewAsync(IServiceProvider services, CurrentUser caller, User user, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var codes = Totp.NewRecoveryCodes();
        user.TotpRecoveryCodes = Totp.HashRecoveryCodes(codes);
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), RenewedAction, AdminAudit.Describe("User", user.Id, user.Username));
        await db.SaveChangesAsync(cancellationToken);

        var addresses = MailAddresses.Of(user);
        if (addresses.Count > 0)
        {
            var username = user.Username;
            var outbox = services.GetRequiredService<MailOutbox>();
            db.OnCommit(() => outbox.TryQueue((scope, ct) => AccountMail.SendAsync(
                scope, addresses, to => SelfServiceEmails.NewRecoveryCodes(to, username), (_, _, _) => Task.CompletedTask, ct)));
        }

        return codes;
    }
}
