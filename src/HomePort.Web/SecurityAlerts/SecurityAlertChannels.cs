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

/// <summary>Sends one alert through one channel, once (<see cref="SecurityAlertSender"/> retries). Scoped.</summary>
internal sealed class SecurityAlertChannels(HomePortDb db, SecretStore secrets, Mailer mailer, IHttpClientFactory clients)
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

    public Task<ChannelResult> SendAsync(AlertChannel channel, SecurityAlert alert, SecurityAlertSettings settings, CancellationToken cancellationToken) => channel switch
    {
        AlertChannel.Email => EmailAsync(alert, settings, cancellationToken),
        AlertChannel.Webhook => WebhookAsync(alert, settings, cancellationToken),
        _ => NtfyAsync(alert, settings, cancellationToken),
    };

    /// <summary>The chosen admins' addresses: accounts still in the Admin group, not disabled, with a usable email.</summary>
    public static async Task<List<string>> RecipientsAsync(HomePortDb db, IReadOnlyCollection<int> userIds, CancellationToken cancellationToken)
    {
        var emails = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && u.GroupId == GroupLevels.Admin && !u.Disabled)
            .Select(u => u.Email)
            .ToListAsync(cancellationToken);
        return [.. emails.Where(e => MailAddresses.IsUsable(e) && !User.IsReservedEmail(e)).Select(e => e!).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private async Task<ChannelResult> EmailAsync(SecurityAlert alert, SecurityAlertSettings settings, CancellationToken cancellationToken)
    {
        var recipients = await RecipientsAsync(db, settings.Email.UserIds, cancellationToken);
        if (recipients.Count == 0)
        {
            return new(false, "No chosen admin has an email address", Retry: false);
        }

        var linkBase = mailer.LinkBase(await mailer.GetSettingsAsync(cancellationToken));
        var body = SecurityAlertPayload.EmailBody(alert, linkBase);
        var sent = 0;
        string? failure = null;
        foreach (var to in recipients)
        {
            try
            {
                await mailer.SendAsync(new OutgoingMail(to, SecurityAlertPayload.EmailSubject(alert), body), cancellationToken);
                sent++;
            }
            catch (MailException exception)
            {
                failure = exception.Message;
            }
        }

        return sent == recipients.Count ? new(true, $"Sent to {Admins(sent)}", false)
            : sent > 0 ? new(true, $"Sent to {sent} of {Admins(recipients.Count)}; {failure}", false)
            : new(false, failure ?? "Not sent", Retry: true);
    }

    private async Task<ChannelResult> WebhookAsync(SecurityAlert alert, SecurityAlertSettings settings, CancellationToken cancellationToken)
    {
        var webhook = settings.Webhook;
        var url = await secrets.GetAsync(SecurityAlertSettings.WebhookUrlName, cancellationToken) ?? string.Empty;
        if (url.Length == 0)
        {
            return new(false, "No webhook address is stored", Retry: false);
        }

        if (SecurityAlertNetwork.Problem(url, "webhook address", webhook.AllowLan) is { } problem)
        {
            return new(false, problem, Retry: false);
        }

        if (await secrets.GetAsync(SecurityAlertSettings.WebhookSecretName, cancellationToken) is not { Length: > 0 } secret)
        {
            return new(false, "No signing secret is stored", Retry: false);
        }

        var body = SecurityAlertPayload.Webhook(alert);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body) };
        request.Headers.Add(SecurityAlertPayload.EventHeader, SecurityAlert.Key(alert.Event));
        request.Headers.Add(SecurityAlertPayload.SignatureHeader, SecurityAlertPayload.Sign(body, secret));
        return await PostAsync(request, webhook.AllowLan, cancellationToken);
    }

    private async Task<ChannelResult> NtfyAsync(SecurityAlert alert, SecurityAlertSettings settings, CancellationToken cancellationToken)
    {
        var ntfy = settings.Ntfy;
        if (SecurityAlertNetwork.Problem(ntfy.Server, "ntfy server", ntfy.AllowLan) is { } problem)
        {
            return new(false, problem, Retry: false);
        }

        var topic = await secrets.GetAsync(SecurityAlertSettings.NtfyTopicName, cancellationToken);
        if (!SecurityAlertsAdmin.IsTopic(topic))
        {
            return new(false, "No usable ntfy topic is set", Retry: false);
        }

        var root = new Uri(ntfy.Server.TrimEnd('/') + "/");
        using var request = new HttpRequestMessage(HttpMethod.Post, root) { Content = Json(SecurityAlertPayload.Ntfy(alert, topic)) };
        if (await secrets.GetAsync(SecurityAlertSettings.NtfyTokenName, cancellationToken) is { Length: > 0 } token)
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

    private static string Admins(int count) => count == 1 ? "1 admin" : $"{count.ToString(System.Globalization.CultureInfo.InvariantCulture)} admins";
}
