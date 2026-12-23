using System.Net;
using System.Net.Http.Headers;
using HomePort.Data;
using HomePort.Web.Mail;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

internal enum AlertChannel
{
    Email,
    Webhook,
    Ntfy,
}

/// <summary>How one try went. <see cref="Detail"/> is safe to show and audit: never a server's reply, a URL path or a secret.</summary>
internal sealed record ChannelResult(bool Delivered, string Detail, bool Retry);

/// <summary>
/// One address an admin's alert is emailed to; <see cref="First"/> when it's the first one HomePort can send to for them
/// (their primary one, when that's usable).
/// </summary>
internal sealed record EmailRecipient(int UserId, string Address, bool First);

/// <summary>
/// Sends one alert through one channel (for email, to one address), once (<see cref="SecurityAlertSender"/> retries),
/// with the settings and secrets of one <see cref="SecurityAlertConfig"/>. Scoped.
/// </summary>
internal sealed class SecurityAlertChannels(Mailer mailer, IHttpClientFactory clients)
{
    public static string Name(AlertChannel channel) => channel switch
    {
        AlertChannel.Email => "email",
        AlertChannel.Webhook => "webhook",
        _ => "ntfy",
    };

    public static string Words(AlertChannel channel) => channel switch
    {
        AlertChannel.Email => "Email",
        AlertChannel.Webhook => "Webhook",
        _ => "ntfy",
    };

    public static IEnumerable<AlertChannel> Enabled(SecurityAlertSettings settings)
    {
        if (settings.Email.Enabled)
        {
            yield return AlertChannel.Email;
        }

        if (settings.Webhook.Enabled)
        {
            yield return AlertChannel.Webhook;
        }

        if (settings.Ntfy.Enabled)
        {
            yield return AlertChannel.Ntfy;
        }
    }

    /// <summary>
    /// Sends <paramref name="alert"/>; for email, <paramref name="recipient"/> is one of an admin's addresses and
    /// <paramref name="mail"/> the email settings read for this try (<see cref="ReadMailAsync"/>), both null otherwise.
    /// </summary>
    public Task<ChannelResult> SendAsync(
        AlertChannel channel, SecurityAlert alert, SecurityAlertConfig config, string? recipient, MailServer? mail, CancellationToken cancellationToken) => channel switch
    {
        AlertChannel.Email => EmailAsync(alert, mail, recipient, cancellationToken),
        AlertChannel.Webhook => WebhookAsync(alert, config, cancellationToken),
        _ => NtfyAsync(alert, config, cancellationToken),
    };

    /// <summary>
    /// The email settings and password, read apart from sending so a failed read (the database) can be told from a
    /// failed send: the sender tries the read again later without counting it as a try.
    /// </summary>
    public Task<MailServer> ReadMailAsync(CancellationToken cancellationToken) => mailer.ReadServerAsync(cancellationToken);

    /// <summary>
    /// Every address of the chosen admins (<see cref="MailAddresses.Of"/>), each once, each admin's first one ahead of the
    /// rest: accounts still in the Admin group, neither disabled nor locked.
    /// </summary>
    public static async Task<List<EmailRecipient>> RecipientsAsync(HomePortDb db, IReadOnlyCollection<int> userIds, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken);
        return [.. users
            .SelectMany(u => MailAddresses.Of(u).Select((address, index) => new EmailRecipient(u.Id, address, index == 0)))
            .OrderByDescending(recipient => recipient.First)
            .DistinctBy(recipient => recipient.Address, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Whether <paramref name="recipient"/> may still get alerts: still an Admin, neither disabled nor locked, and the
    /// address still theirs. Checked before every try, retries included, since a demoted admin mustn't get the next one.
    /// </summary>
    public static async Task<bool> IsStillRecipientAsync(HomePortDb db, EmailRecipient recipient, CancellationToken cancellationToken)
    {
        // By the indexed identifier rows: an account may list thousands of addresses, and this runs for every message.
        var key = UserIdentifier.KeyOf(recipient.Address);
        return await db.UserIdentifiers.AsNoTracking().AnyAsync(
            row => row.UserId == recipient.UserId && row.Key == key &&
                (row.Kind == UserIdentifier.EmailKind || row.Kind == UserIdentifier.OtherEmailKind) &&
                row.User!.GroupId == GroupLevels.Admin && !row.User.Disabled && !row.User.Locked,
            cancellationToken);
    }

    private async Task<ChannelResult> EmailAsync(SecurityAlert alert, MailServer? mail, string? to, CancellationToken cancellationToken)
    {
        if (to is null)
        {
            return new(false, "No chosen admin has an email address", Retry: false);
        }

        ArgumentNullException.ThrowIfNull(mail);
        try
        {
            await mailer.SendAsync(mail, new OutgoingMail(to, SecurityAlertPayload.EmailSubject(alert), SecurityAlertPayload.EmailBody(alert, mailer.LinkBase(mail.Settings))),
                cancellationToken);
            return new(true, $"Sent to {MailAddresses.Mask(to)}", false);
        }
        catch (MailException exception)
        {
            return new(false, $"{MailAddresses.Mask(to)}: {exception.Message}", Retry: true);
        }
    }

    private async Task<ChannelResult> WebhookAsync(SecurityAlert alert, SecurityAlertConfig config, CancellationToken cancellationToken)
    {
        var webhook = config.Settings.Webhook;
        var url = config.WebhookUrl ?? string.Empty;
        if (url.Length == 0)
        {
            return new(false, "No webhook address is stored", Retry: false);
        }

        if (SecurityAlertNetwork.Problem(url, "webhook address", webhook.AllowLan) is { } problem)
        {
            return new(false, problem, Retry: false);
        }

        if (config.WebhookSecret is not { Length: > 0 } secret)
        {
            return new(false, "No signing secret is stored", Retry: false);
        }

        var body = SecurityAlertPayload.Webhook(alert);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body) };
        request.Headers.Add(SecurityAlertPayload.EventHeader, SecurityAlert.Key(alert.Event));
        request.Headers.Add(SecurityAlertPayload.SignatureHeader, SecurityAlertPayload.Sign(body, secret));
        return await PostAsync(request, webhook.AllowLan, cancellationToken);
    }

    private async Task<ChannelResult> NtfyAsync(SecurityAlert alert, SecurityAlertConfig config, CancellationToken cancellationToken)
    {
        var ntfy = config.Settings.Ntfy;
        if (SecurityAlertNetwork.Problem(ntfy.Server, "ntfy server", ntfy.AllowLan) is { } problem)
        {
            return new(false, problem, Retry: false);
        }

        var topic = config.NtfyTopic;
        if (!SecurityAlertsAdmin.IsTopic(topic))
        {
            return new(false, "No usable ntfy topic is set", Retry: false);
        }

        var root = SecurityAlertNetwork.PublishUri(ntfy.Server);
        using var request = new HttpRequestMessage(HttpMethod.Post, root) { Content = Json(SecurityAlertPayload.Ntfy(alert, topic)) };
        if (config.NtfyToken is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await PostAsync(request, ntfy.AllowLan, cancellationToken);
    }

    private async Task<ChannelResult> PostAsync(HttpRequestMessage request, bool allowLan, CancellationToken cancellationToken)
    {
        var client = clients.CreateClient(allowLan ? SecurityAlertNetwork.LanClient : SecurityAlertNetwork.Client);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            var words = $"HTTP {status.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            return response.IsSuccessStatusCode
                ? new(true, words, false)
                : new(false, words, Retry: status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
        }
        catch (HttpRequestException exception) when (SecurityAlertNetwork.IsBlockedAddress(exception))
        {
            return new(false, "Address not allowed (loopback, link-local, metadata, or LAN without \"Allow LAN addresses\")", Retry: false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, $"No answer within {(int)SecurityAlertNetwork.Timeout.TotalSeconds} seconds", Retry: true);
        }
        catch (HttpRequestException)
        {
            // The type only: messages can carry the address, whose path may hold a token.
            return new(false, "Couldn't connect or the certificate was refused", Retry: true);
        }
    }

    private static ByteArrayContent Json(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

}

