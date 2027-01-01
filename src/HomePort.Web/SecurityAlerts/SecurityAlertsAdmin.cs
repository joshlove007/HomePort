using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>The channel secrets as the page sends them: <see cref="SecretStore.Masked"/> keeps, empty removes, anything else replaces.</summary>
internal sealed record SecurityAlertSecrets(string? WebhookUrl, string? WebhookSecret, string? NtfyTopic, string? NtfyToken);

/// <summary>
/// The Security alerts page's changes and its test buttons, checked on the server. Admins only: the settings decide
/// who hears about attacks and hold the channels' secrets. Every action re-reads the caller first.
/// </summary>
internal static partial class SecurityAlertsAdmin
{
    public const string AdminOnly = "Only Admins can change security alerts or send a test alert.";
    public const string TooManyTests = "That's a lot of test alerts. Try again in a few minutes.";
    public const string NeedsSecret = "Generate or enter a signing secret for the webhook.";
    public const string ReenterNtfy = "Enter the ntfy topic and token again (or clear them) when you change the ntfy server.";
    private const string ChooseAdmin = "Choose at least one admin to email.";
    private const string HighRefusal =
        "Alerting less, turning a channel on, and where a channel sends to are High risk: that needs a token with admin:high, or a person.";

    public const int MinSecretLength = 16;
    public const int TestsPerWindow = 10;

    /// <summary>The audit action for a Logbook sender kind's alerts being switched off.</summary>
    public const string SourceOffAction = "alerts.source-off";
    public static readonly TimeSpan TestWindow = TimeSpan.FromMinutes(10);

    /// <summary>An ntfy topic: 1 to 64 letters, digits, <c>-</c> and <c>_</c>.</summary>
    public static bool IsTopic([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? topic) => topic is not null && Topic().IsMatch(topic);

    /// <summary>What's wrong with <paramref name="settings"/> apart from its secrets and in which field (<c>PATCH /settings/security-alerts</c>), or null. Trims it first.</summary>
    public static (string Field, string Message)? Problem(SecurityAlertSettings settings)
    {
        settings.Ntfy.Server = settings.Ntfy.Server.Trim();
        if (settings.FailedSignInCount is < 2 or > 1000)
        {
            return ("failedSignInCount", "Alert after between 2 and 1000 failed sign-ins.");
        }

        if (settings.FailedSignInMinutes is < 1 or > 24 * 60)
        {
            return ("failedSignInMinutes", "Count failed sign-ins over 1 minute to 24 hours.");
        }

        if (settings.Email.Enabled && settings.Email.UserIds.Count == 0)
        {
            return ("emailUserIds", ChooseAdmin);
        }

        return settings.Ntfy.Enabled && SecurityAlertNetwork.Problem(settings.Ntfy.Server, "ntfy server", settings.Ntfy.AllowLan) is { } server ? ("ntfyServer", server) : null;
    }

    /// <summary>
    /// Saves the settings and the channel secrets as an Admin, for the page and <c>PATCH /settings/security-alerts</c>; run in a transaction. Each secret follows
    /// <see cref="SecretStore.ApplyAsync"/> (masked = unchanged, empty = removed). The webhook address and the ntfy topic
    /// are checked as typed or, when kept, as stored, so a kept address still has to pass "Allow LAN addresses". A channel
    /// that's off keeps what was saved for it, secrets and chosen admins included: the page folds its fields away, so
    /// nothing typed there is checked or saved (<see cref="KeepChannelsThatAreOff"/>).
    /// </summary>
    public static async Task<AdminError?> SaveAsync(AdminCall call, SecurityAlertSettings submitted, SecurityAlertSecrets typed)
    {
        var (services, caller) = (call.Services, call.Caller);
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var saved = await SecurityAlertSettings.LoadAsync(store, CancellationToken.None);
        typed = KeepChannelsThatAreOff(submitted, saved, typed);
        // Checked, compared and stored as the same value.
        typed = typed with
        {
            WebhookSecret = SecretStore.Cleaned(SecurityAlertSettings.WebhookSecretName, typed.WebhookSecret),
            NtfyToken = SecretStore.Cleaned(SecurityAlertSettings.NtfyTokenName, typed.NtfyToken),
        };
        typed = new SecurityAlertSecrets(
            await SentAsync(SecurityAlertSettings.WebhookUrlName, typed.WebhookUrl),
            await SentAsync(SecurityAlertSettings.WebhookSecretName, typed.WebhookSecret),
            await SentAsync(SecurityAlertSettings.NtfyTopicName, typed.NtfyTopic),
            await SentAsync(SecurityAlertSettings.NtfyTokenName, typed.NtfyToken));
        if (Problem(submitted) is { } problem)
        {
            return Invalid(problem.Field, problem.Message);
        }

        var url = SecretStore.KeepsStored(typed.WebhookUrl) ? await secrets.GetAsync(SecurityAlertSettings.WebhookUrlName) ?? string.Empty : typed.WebhookUrl.Trim();
        if (submitted.Webhook.Enabled && url.Length > 0 && SecurityAlertNetwork.Problem(url, "webhook address", submitted.Webhook.AllowLan) is { } webhook)
        {
            return Invalid("webhookUrl", webhook);
        }

        if (submitted.Webhook.Enabled && url.Length == 0)
        {
            return Invalid("webhookUrl", "Enter the webhook address.");
        }

        if (!SecretStore.KeepsStored(typed.WebhookSecret) && typed.WebhookSecret.Length is > 0 and < MinSecretLength)
        {
            return Invalid("webhookSecret", $"Use a signing secret of at least {MinSecretLength} characters.");
        }

        var hasSecret = SecretStore.KeepsStored(typed.WebhookSecret)
            ? await secrets.ExistsAsync(SecurityAlertSettings.WebhookSecretName)
            : typed.WebhookSecret.Length > 0;
        if (submitted.Webhook.Enabled && !hasSecret)
        {
            return Invalid("webhookSecret", NeedsSecret);
        }

        // The topic (on ntfy.sh, a read credential) and the token go to the server, so they only stay with the server
        // they were saved for.
        var serverChanged = !SecurityAlertNetwork.SameServer(saved.Ntfy.Server, submitted.Ntfy.Server);
        if (serverChanged &&
            ((SecretStore.KeepsStored(typed.NtfyToken) && await secrets.ExistsAsync(SecurityAlertSettings.NtfyTokenName)) ||
             (SecretStore.KeepsStored(typed.NtfyTopic) && await secrets.ExistsAsync(SecurityAlertSettings.NtfyTopicName))))
        {
            return Invalid("ntfyTopic", ReenterNtfy);
        }

        var topic = SecretStore.KeepsStored(typed.NtfyTopic) ? await secrets.GetAsync(SecurityAlertSettings.NtfyTopicName) ?? string.Empty : typed.NtfyTopic.Trim();
        if (submitted.Ntfy.Enabled && !IsTopic(topic))
        {
            return Invalid("ntfyTopic", "The ntfy topic is 1 to 64 letters, digits, - and _.");
        }

        if (submitted.Email.Enabled)
        {
            var admins = await db.Users.AsNoTracking().Where(u => u.GroupId == GroupLevels.Admin).Select(u => u.Id).ToListAsync();
            submitted.Email.UserIds = [.. submitted.Email.UserIds.Distinct().Where(admins.Contains)];
            // Checked again once only Admins are left, so email can't be saved on with nobody to send to.
            if (submitted.Email.UserIds.Count == 0)
            {
                return Invalid("emailUserIds", ChooseAdmin);
            }
        }

        // A secret that's sent always asks, and is always stored and audited as a new one, whatever is stored now.
        if ((Quiets(saved, submitted) || SendsElsewhere(saved, submitted) || typed != new SecurityAlertSecrets(null, null, null, null)) &&
            (call.HighRisk("Alerting less, or somewhere else", HighRefusal) ?? await call.ConfirmAsync(ConfirmGroup.Mail, CancellationToken.None)) is { } refused)
        {
            return refused;
        }

        submitted.Webhook.Host = url.Length == 0 ? string.Empty : SecurityAlertNetwork.HostOf(url);
        await store.SaveAsync(SecurityAlertSettings.Section, submitted);
        await secrets.ApplyAsync(SecurityAlertSettings.WebhookUrlName, SecretStore.KeepsStored(typed.WebhookUrl) ? null : url);
        await secrets.ApplyAsync(SecurityAlertSettings.WebhookSecretName, typed.WebhookSecret);
        await secrets.ApplyAsync(SecurityAlertSettings.NtfyTopicName, SecretStore.KeepsStored(typed.NtfyTopic) ? null : topic);
        await secrets.ApplyAsync(SecurityAlertSettings.NtfyTokenName, typed.NtfyToken);
        var changed = ChangedFields.Between(saved, submitted);
        changed.Remove("anyChannel");
        AdminAudit.Add(call, "alerts.settings", $"Changed: {ChangedFields.Words(changed)}. {Describe(submitted, typed)}");
        // Switching an app's alerts off is a security event of its own: it's emailed (AuditAlerts).
        foreach (var kind in new[] { SecurityEvent.RiggingAlert, SecurityEvent.ShipAlert }.Where(kind => saved.IsOn(kind) && !submitted.IsOn(kind)))
        {
            AdminAudit.Add(call, SourceOffAction, $"Switched off {SecurityAlert.Words(kind).ToLowerInvariant()}s");
        }
        await db.SaveChangesAsync();
        return null;

        // Null for a secret that stays as it is: the mask, or an empty field where nothing is stored.
        async Task<string?> SentAsync(string name, string? value) =>
            SecretStore.KeepsStored(value) || (string.IsNullOrWhiteSpace(value) && !await secrets.ExistsAsync(name)) ? null : value;
    }

    // Whether alerts reach somebody or something they didn't before. A channel's new secret counts too (SaveAsync).
    private static bool SendsElsewhere(SecurityAlertSettings before, SecurityAlertSettings after) =>
        (after.Email.Enabled && (!before.Email.Enabled || after.Email.UserIds.Except(before.Email.UserIds).Any())) ||
        (after.Webhook.Enabled && (!before.Webhook.Enabled || before.Webhook.AllowLan != after.Webhook.AllowLan)) ||
        (after.Ntfy.Enabled && (!before.Ntfy.Enabled || before.Ntfy.AllowLan != after.Ntfy.AllowLan || !SecurityAlertNetwork.SameServer(before.Ntfy.Server, after.Ntfy.Server)));

    // Whether somebody who heard about something wouldn't any more.
    private static bool Quiets(SecurityAlertSettings before, SecurityAlertSettings after) =>
        Enum.GetValues<SecurityEvent>().Any(kind => kind != SecurityEvent.Test && before.IsOn(kind) && !after.IsOn(kind)) ||
        after.FailedSignInCount > before.FailedSignInCount || after.FailedSignInMinutes < before.FailedSignInMinutes ||
        (before.Email.Enabled && (!after.Email.Enabled || before.Email.UserIds.Except(after.Email.UserIds).Any())) ||
        (before.Webhook.Enabled && !after.Webhook.Enabled) || (before.Ntfy.Enabled && !after.Ntfy.Enabled);

    /// <summary>
    /// Puts back the saved channel, but for being off, when it's off, and keeps its secrets as stored: email its chosen
    /// admins as saved, the ntfy channel its server too, so a kept topic never moves to another server unchecked.
    /// </summary>
    private static SecurityAlertSecrets KeepChannelsThatAreOff(SecurityAlertSettings submitted, SecurityAlertSettings saved, SecurityAlertSecrets typed)
    {
        if (!submitted.Email.Enabled)
        {
            submitted.Email = new() { UserIds = saved.Email.UserIds, Other = saved.Email.Other };
        }

        if (!submitted.Webhook.Enabled)
        {
            submitted.Webhook = new() { Host = saved.Webhook.Host, AllowLan = saved.Webhook.AllowLan, Other = saved.Webhook.Other };
            typed = typed with { WebhookUrl = null, WebhookSecret = null };
        }

        if (!submitted.Ntfy.Enabled)
        {
            submitted.Ntfy = new() { Server = saved.Ntfy.Server, AllowLan = saved.Ntfy.AllowLan, Other = saved.Ntfy.Other };
            typed = typed with { NtfyTopic = null, NtfyToken = null };
        }

        return typed;
    }

    private static AdminError Invalid(string field, string message) => ApiBody.FieldError(field, message);

    // "Events on: new admin, import; channels on: email (2 admins), webhook (hooks.example.com); webhook secret changed".
    private static string Describe(SecurityAlertSettings settings, SecurityAlertSecrets typed)
    {
        var events = Enum.GetValues<SecurityEvent>().Where(e => e != SecurityEvent.Test && settings.IsOn(e)).Select(e => SecurityAlert.Words(e).ToLowerInvariant()).ToList();
        var channels = new List<string>();
        if (settings.Email.Enabled)
        {
            channels.Add($"email ({settings.Email.UserIds.Count} admin(s))");
        }

        if (settings.Webhook.Enabled)
        {
            channels.Add($"webhook ({settings.Webhook.Host}{(settings.Webhook.AllowLan ? ", LAN allowed" : string.Empty)})");
        }

        if (settings.Ntfy.Enabled)
        {
            channels.Add($"ntfy ({SecurityAlertNetwork.HostOf(settings.Ntfy.Server)}{(settings.Ntfy.AllowLan ? ", LAN allowed" : string.Empty)})");
        }

        var detail = $"Events on: {(events.Count == 0 ? "none" : string.Join(", ", events))}; channels on: {(channels.Count == 0 ? "none" : string.Join(", ", channels))}";
        foreach (var (value, name) in new[] { (typed.WebhookUrl, "webhook address"), (typed.WebhookSecret, "webhook secret"), (typed.NtfyTopic, "ntfy topic"), (typed.NtfyToken, "ntfy token") })
        {
            if (!SecretStore.KeepsStored(value))
            {
                detail += value.Trim().Length == 0 ? $"; {name} removed" : $"; {name} changed";
            }
        }

        return detail;
    }

    /// <summary>
    /// Sends a test alert through <paramref name="channel"/> with the saved settings, once and right away, as an Admin
    /// (limited per admin). Returns whether it arrived at the other end and what to show.
    /// </summary>
    public static async Task<(bool Sent, string Message)> SendTestAsync(IServiceScopeFactory scopes, CurrentUser caller, AlertChannel channel, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var current = await AdminPage.ResolveCallerAsync(db, caller, time.GetUtcNow().UtcDateTime, cancellationToken);
        if (current is null || current.GroupId != GroupLevels.Admin)
        {
            return (false, AdminOnly);
        }

        if (!services.GetRequiredService<RequestLimits>().TryHit($"alerts-test:{current.Id}", TestsPerWindow, TestWindow))
        {
            return (false, TooManyTests);
        }

        var config = await SecurityAlertConfig.ReadAsync(services, cancellationToken);
        var name = AuditAlerts.Name(current.Username);
        var alert = new SecurityAlert(SecurityEvent.Test, "Test alert",
            $"This is a test of HomePort's security alerts, sent by {name} through {SecurityAlertChannels.Words(channel)}. If you can read it, this channel works.",
            time.GetUtcNow().UtcDateTime, "test", current.Username);
        // Email goes to each chosen admin separately, like an alert.
        List<string?> recipients = channel == AlertChannel.Email
            ? [.. (await SecurityAlertChannels.RecipientsAsync(db, config.Settings.Email.UserIds, cancellationToken)).Select(r => r.Address)]
            : [null];
        if (recipients.Count == 0)
        {
            recipients.Add(null);
        }

        var results = new List<ChannelResult>();
        var sender = services.GetRequiredService<SecurityAlertSender>();
        sender.TestStarted(alert.Id);
        try
        {
            var channels = services.GetRequiredService<SecurityAlertChannels>();
            var mail = channel == AlertChannel.Email ? await channels.ReadMailAsync(cancellationToken) : null;
            foreach (var to in recipients)
            {
                var result = await channels.SendAsync(channel, alert, config, to, mail, cancellationToken);
                await SecurityAlertSender.RecordAsync(scopes, time, channel, alert, result, attempts: 1, audit: false, target: null, cancellationToken);
                results.Add(result);
            }
        }
        finally
        {
            sender.TestFinished(alert.Id);
        }

        var sent = results.All(r => r.Delivered);
        // With many addresses, the count and the failures, not a line for each.
        var shown = results.Count > 5 ? [.. results.Where(r => !r.Delivered).Take(5)] : results;
        var detail = string.Join("; ", shown.Select(r => r.Detail));
        if (shown.Count < results.Count)
        {
            detail = $"{results.Count(r => r.Delivered)} of {results.Count} addresses{(detail.Length > 0 ? "; " + detail : "")}";
        }
        AdminAudit.Add(db, current, time, sent ? "alerts.test" : "alerts.test.failed", $"{SecurityAlertChannels.Words(channel)}: {detail}");
        await db.SaveChangesAsync(cancellationToken);
        return sent ? (true, $"Test alert sent ({detail})") : (false, $"Test alert not sent: {detail}");
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Topic();
}
