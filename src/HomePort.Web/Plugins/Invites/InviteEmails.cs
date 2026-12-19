using System.Globalization;
using HomePort.Web.Mail;

namespace HomePort.Web.Plugins.Invites;

/// <summary>The invite email. Plain text, no tracking, one link to HomePort itself.</summary>
internal static class InviteEmails
{
    public static OutgoingMail Invitation(string to, string? name, string inviter, Uri linkBase, string code, DateTime expires)
    {
        var link = Mailer.Link(linkBase, $"{InviteRules.RedeemPath.TrimStart('/')}?code={Uri.EscapeDataString(code)}");
        var page = Mailer.Link(linkBase, InviteRules.RedeemPath.TrimStart('/'));
        var greeting = string.IsNullOrWhiteSpace(name) ? "Hello," : $"Hello {name},";
        return new OutgoingMail(to, "You're invited to HomePort",
            $"""
            {greeting}

            {inviter} invited you to HomePort. To create your account, open this link:

            {link}

            Or go to {page} and enter the code {code}.

            The invite works until {expires.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. If you weren't expecting it, you can ignore this email.
            """);
    }
}
