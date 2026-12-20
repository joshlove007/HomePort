using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Mail;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// A channel as saved: Off, Needs setup (on but missing something), Problem (its latest delivery failed) or OK.
/// <paramref name="Used"/> once anything, a test included, went through it.
/// </summary>
internal sealed record AlertChannelState(AlertChannel Channel, AdminStatus Status, bool Used)
{
    /// <summary>"Ready" while it's set up but nothing went through it yet: ready, not known to work.</summary>
    public string? Label => Status == AdminStatus.Ok && !Used ? "Ready" : null;
}

/// <summary>
/// Whether the saved security alerts reach anyone, in words, for the page's status strip and the admin Overview:
/// "Not delivering: turn on email, a webhook or ntfy", "Delivering to ntfy · webhook has a problem".
/// </summary>
internal sealed record SecurityAlertStatus(int EventsOn, IReadOnlyList<AlertChannelState> Channels)
{
    /// <summary>The events with a switch on the page.</summary>
    public static readonly int EventCount = Enum.GetValues<SecurityEvent>().Count(kind => kind != SecurityEvent.Test);

    public AlertChannelState this[AlertChannel channel] => Channels.First(state => state.Channel == channel);

    /// <summary>Some alert is on and at least one channel is set up and its latest delivery didn't fail.</summary>
    public bool Delivering => EventsOn > 0 && Channels.Any(state => state.Status == AdminStatus.Ok);

    /// <summary>OK when every channel that's on works, Off with no event on, otherwise Needs setup (amber).</summary>
    public AdminStatus Status =>
        EventsOn == 0 ? AdminStatus.Off
        : Delivering && Channels.All(state => state.Status is AdminStatus.Ok or AdminStatus.Off) ? AdminStatus.Ok
        : AdminStatus.NeedsSetup;

    public string EventsText => $"{EventsOn} of {EventCount} alerts on";

    public string Summary
    {
        get
        {
            if (EventsOn == 0)
            {
                return "Off: no alerts are switched on";
            }

            var working = Channels.Where(state => state.Status == AdminStatus.Ok).Select(state => SecurityAlertChannels.Name(state.Channel)).ToList();
            var issues = Channels.Where(state => state.Status is AdminStatus.NeedsSetup or AdminStatus.Problem)
                .Select(state => SecurityAlertChannels.Name(state.Channel) + (state.Status == AdminStatus.Problem ? " has a problem" : " needs setup"))
                .ToList();
            if (working.Count > 0)
            {
                return string.Join(" · ", [$"Delivering to {List(working)}", .. issues]);
            }

            return issues.Count > 0 ? "Not delivering: " + string.Join(" · ", issues) : "Not delivering: turn on email, a webhook or ntfy";
        }
    }

    /// <param name="emailRecipients">How many of the chosen admins an alert would reach now (<see cref="SecurityAlertChannels.RecipientsAsync"/>).</param>
    /// <param name="lastDelivered">
    /// Whether a channel's latest alert arrived (for email, at every admin it went to), or null if nothing went through it yet.
    /// </param>
    public static SecurityAlertStatus From(SecurityAlertSettings settings, bool mailConfigured, int emailRecipients, bool hasWebhookUrl, bool hasWebhookSecret,
        bool hasNtfyTopic, Func<AlertChannel, bool?> lastDelivered)
    {
        AlertChannelState State(AlertChannel channel, bool enabled, bool ready)
        {
            var last = lastDelivered(channel);
            var status = !enabled ? AdminStatus.Off
                : !ready ? AdminStatus.NeedsSetup
                : last == false ? AdminStatus.Problem
                : AdminStatus.Ok;
            return new(channel, status, last is not null);
        }

        return new(
            Enum.GetValues<SecurityEvent>().Count(kind => kind != SecurityEvent.Test && settings.IsOn(kind)),
            [
                State(AlertChannel.Email, settings.Email.Enabled, mailConfigured && emailRecipients > 0),
                State(AlertChannel.Webhook, settings.Webhook.Enabled, hasWebhookUrl && hasWebhookSecret),
                State(AlertChannel.Ntfy, settings.Ntfy.Enabled, hasNtfyTopic),
            ]);
    }

    /// <summary>
    /// The saved settings, which secrets are stored, whether email is set up and reaches anyone, and how each channel's
    /// latest alert went.
    /// </summary>
    public static async Task<SecurityAlertStatus> LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var secrets = services.GetRequiredService<SecretStore>();
        var settings = await SecurityAlertSettings.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var mailConfigured = (await services.GetRequiredService<Mailer>().GetSettingsAsync(cancellationToken)).IsConfigured;
        var recipients = await SecurityAlertChannels.RecipientsAsync(db, settings.Email.UserIds, cancellationToken);
        var last = new Dictionary<AlertChannel, bool?>();
        foreach (var channel in Enum.GetValues<AlertChannel>())
        {
            last[channel] = await LastDeliveredAsync(db, SecurityAlertChannels.Name(channel), cancellationToken);
        }

        return From(settings, mailConfigured, recipients.Count,
            await secrets.ExistsAsync(SecurityAlertSettings.WebhookUrlName, cancellationToken),
            await secrets.ExistsAsync(SecurityAlertSettings.WebhookSecretName, cancellationToken),
            await secrets.ExistsAsync(SecurityAlertSettings.NtfyTopicName, cancellationToken),
            channel => last[channel]);
    }

    /// <summary>
    /// Whether the channel's latest alert arrived everywhere it went. Email records a row per admin, so every row of that
    /// alert counts (by its id; rows from before alerts had one, by their time).
    /// </summary>
    internal static async Task<bool?> LastDeliveredAsync(HomePortDb db, string channel, CancellationToken cancellationToken)
    {
        var rows = db.SecurityAlertDeliveries.AsNoTracking().Where(delivery => delivery.Channel == channel);
        var newest = await rows.OrderByDescending(delivery => delivery.Time).ThenByDescending(delivery => delivery.Id)
            .Select(delivery => new { delivery.AlertId, delivery.Time })
            .FirstOrDefaultAsync(cancellationToken);
        if (newest is null)
        {
            return null;
        }

        var alert = newest.AlertId is { } id ? rows.Where(delivery => delivery.AlertId == id) : rows.Where(delivery => delivery.Time == newest.Time);
        return !await alert.AnyAsync(delivery => !delivery.Delivered, cancellationToken);
    }

    // "email", "email and ntfy", "email, webhook and ntfy".
    private static string List(List<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];
}
