using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The Security alerts page's changes and its test buttons, checked on the server. Admins only: the settings decide
/// who hears about attacks and hold the webhook secret and ntfy token. Every action re-reads the caller first.
/// </summary>
internal static partial class SecurityAlertsAdmin
{
    public const string AdminOnly = "Only Admins can change security alerts or send a test alert.";
    public const string TooManyTests = "That's a lot of test alerts. Try again in a few minutes.";
    public const string NeedsSecret = "Generate or enter a signing secret for the webhook.";
    public const string ReenterToken = "Enter the ntfy token again (or clear it) when you change the ntfy server.";
    public const int MinSecretLength = 16;
    public const int TestsPerWindow = 10;
    public static readonly TimeSpan TestWindow = TimeSpan.FromMinutes(10);

    /// <summary>An ntfy topic: 1 to 64 letters, digits, <c>-</c> and <c>_</c>.</summary>
    public static bool IsTopic(string? topic) => topic is not null && Topic().IsMatch(topic);

    /// <summary>What's wrong with <paramref name="settings"/>, or null. Trims it first.</summary>
    public static string? Problem(SecurityAlertSettings settings)
    {
        settings.Webhook.Url = settings.Webhook.Url.Trim();
        settings.Ntfy.Server = settings.Ntfy.Server.Trim();
        settings.Ntfy.Topic = settings.Ntfy.Topic.Trim();
        if (settings.FailedSignInCount is < 2 or > 1000)
        {
            return "Alert after between 2 and 1000 failed sign-ins.";
        }

        if (settings.FailedSignInMinutes is < 1 or > 24 * 60)
        {
            return "Count failed sign-ins over 1 minute to 24 hours.";
        }

        if (settings.Email.Enabled && settings.Email.UserIds.Count == 0)
        {
            return "Choose at least one admin to email.";
        }

        if ((settings.Webhook.Enabled || settings.Webhook.Url.Length > 0) &&
            SecurityAlertNetwork.Problem(settings.Webhook.Url, "webhook address", settings.Webhook.AllowLan) is { } webhook)
        {
            return webhook;
        }

        if (settings.Ntfy.Enabled || settings.Ntfy.Topic.Length > 0)
        {
            if (SecurityAlertNetwork.Problem(settings.Ntfy.Server, "ntfy server", settings.Ntfy.AllowLan) is { } ntfy)
            {
                return ntfy;
            }

            if (!IsTopic(settings.Ntfy.Topic))
            {
                return "The ntfy topic is 1 to 64 letters, digits, - and _.";
            }
        }

        return null;
    }

    /// <summary>
    /// Saves the settings, the webhook secret and the ntfy token (masked = unchanged, empty = removed) as an Admin; run
    /// inside the page's change scope.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser caller, SecurityAlertSettings submitted, string? webhookSecret, string? ntfyToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        if (Problem(submitted) is { } problem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        if (!SecretStore.KeepsStored(webhookSecret) && webhookSecret.Length is > 0 and < MinSecretLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Use a signing secret of at least {MinSecretLength} characters.");
        }

        var hasSecret = SecretStore.KeepsStored(webhookSecret)
            ? await secrets.ExistsAsync(SecurityAlertSettings.WebhookSecretName)
            : webhookSecret.Length > 0;
        if (submitted.Webhook.Enabled && !hasSecret)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, NeedsSecret);
        }

        // The token goes to the server as a bearer token, so it only stays with the server it was saved for.
        var saved = await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section);
        if (SecretStore.KeepsStored(ntfyToken) && await secrets.ExistsAsync(SecurityAlertSettings.NtfyTokenName) &&
            !string.Equals(saved.Ntfy.Server.Trim().TrimEnd('/'), submitted.Ntfy.Server.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
        }

        var admins = await db.Users.AsNoTracking().Where(u => u.GroupId == GroupLevels.Admin).Select(u => u.Id).ToListAsync();
        submitted.Email.UserIds = [.. submitted.Email.UserIds.Distinct().Where(admins.Contains)];
        await store.SaveAsync(SecurityAlertSettings.Section, submitted);
        await secrets.ApplyAsync(SecurityAlertSettings.WebhookSecretName, webhookSecret);
        await secrets.ApplyAsync(SecurityAlertSettings.NtfyTokenName, ntfyToken);
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "alerts.settings", Describe(submitted, webhookSecret, ntfyToken));
        await db.SaveChangesAsync();
        return null;
    }

    // "Events on: new admin, import; channels on: email (2 admins), webhook (hooks.example.com); webhook secret changed".
    private static string Describe(SecurityAlertSettings settings, string? webhookSecret, string? ntfyToken)
    {
        var events = Enum.GetValues<SecurityEvent>().Where(e => e != SecurityEvent.Test && settings.IsOn(e)).Select(e => SecurityAlert.Words(e).ToLowerInvariant()).ToList();
        var channels = new List<string>();
        if (settings.Email.Enabled)
        {
            channels.Add($"email ({settings.Email.UserIds.Count} admin(s))");
        }

        if (settings.Webhook.Enabled)
        {
            channels.Add($"webhook ({SecurityAlertNetwork.HostOf(settings.Webhook.Url)}{(settings.Webhook.AllowLan ? ", LAN allowed" : string.Empty)})");
        }

        if (settings.Ntfy.Enabled)
        {
            channels.Add($"ntfy ({SecurityAlertNetwork.HostOf(settings.Ntfy.Server)}{(settings.Ntfy.AllowLan ? ", LAN allowed" : string.Empty)})");
        }

        var detail = $"Events on: {(events.Count == 0 ? "none" : string.Join(", ", events))}; channels on: {(channels.Count == 0 ? "none" : string.Join(", ", channels))}";
        if (!SecretStore.KeepsStored(webhookSecret))
        {
            detail += webhookSecret.Length == 0 ? "; webhook secret removed" : "; webhook secret changed";
        }

        if (!SecretStore.KeepsStored(ntfyToken))
        {
            detail += ntfyToken.Length == 0 ? "; ntfy token removed" : "; ntfy token changed";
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

        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken);
        var name = AuditAlerts.Name(current.Username);
        var alert = new SecurityAlert(SecurityEvent.Test, "Test alert",
            $"This is a test of HomePort's security alerts, sent by {name} through {SecurityAlertChannels.Words(channel)}. If you can read it, this channel works.",
            time.GetUtcNow().UtcDateTime, "test", current.Username);
        var result = await services.GetRequiredService<SecurityAlertChannels>().SendAsync(channel, alert, settings, cancellationToken);
        await SecurityAlertSender.RecordAsync(scopes, time, channel, alert, result, attempts: 1, audit: false, cancellationToken);
        AdminAudit.Add(db, current, time, result.Delivered ? "alerts.test" : "alerts.test.failed", $"{SecurityAlertChannels.Words(channel)}: {result.Detail}");
        await db.SaveChangesAsync(cancellationToken);
        return result.Delivered ? (true, $"Test alert sent ({result.Detail})") : (false, $"Test alert not sent: {result.Detail}");
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Topic();
}
