using HomePort.Data;
using HomePort.Web.SelfService;

namespace HomePort.Web.Mail;

/// <summary>The message to an Admin's old email address (<see cref="AdminEmailChanges"/>), sent in the background.</summary>
internal sealed class AdminEmailNotice(MailOutbox outbox) : IAdminEmailNotice
{
    public void Changed(string oldAddress, string username)
    {
        if (MailAddresses.IsUsable(oldAddress))
        {
            outbox.TryQueue((services, ct) => AccountMail.SendAsync(
                services, [oldAddress], to => SelfServiceEmails.EmailChanged(to, username), (_, delivery, _) =>
                {
                    outbox.ServerSilent |= delivery.NoAnswer;
                    return Task.CompletedTask;
                }, ct));
        }
    }
}
