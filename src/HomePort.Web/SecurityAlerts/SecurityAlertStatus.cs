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
    /// <summary>Set up, but nothing went through it yet, so nobody knows whether it works.</summary>
    public bool Untried => Status == AdminStatus.Ok && !Used;

    /// <summary>What the page shows: null (a dash) while it's <see cref="Untried"/>.</summary>
    public AdminStatus? Shown => Untried ? null : Status;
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

    /// <summary>
    /// OK when something arrived and no channel is known not to work, Off with no event on, null when nothing went
    /// through any channel yet, otherwise Needs setup (amber).
    /// </summary>
    public AdminStatus? Status =>
        EventsOn == 0 ? AdminStatus.Off
        : Channels.Any(state => state.Untried) && Channels.All(state => state.Untried || state.Status == AdminStatus.Off) ? null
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

            var working = Channels.Where(state => state.Status == AdminStatus.Ok && !state.Untried).Select(state => SecurityAlertChannels.Name(state.Channel)).ToList();
            var issues = Channels.Where(state => state.Status is AdminStatus.NeedsSetup or AdminStatus.Problem)
                .Select(state => SecurityAlertChannels.Name(state.Channel) + (state.Status == AdminStatus.Problem ? " has a problem" : " needs setup"))
                .ToList();
            var untried = Channels.Where(state => state.Untried).Select(state => SecurityAlertChannels.Name(state.Channel)).ToList();
            if (untried.Count > 0)
            {
                issues.Insert(0, $"{List(untried)} not tried yet");
            }

            if (working.Count > 0)
            {
                return string.Join(" · ", [$"Delivering to {List(working)}", .. issues]);
            }

            if (untried.Count > 0)
            {
                return Capital(string.Join(" · ", issues));
            }

            return issues.Count > 0 ? "Not delivering: " + string.Join(" · ", issues) : "Not delivering: turn on email, a webhook or ntfy";
        }
    }

    /// <param name="emailRecipients">How many addresses of the chosen admins an alert would reach now (<see cref="SecurityAlertChannels.RecipientsAsync"/>).</param>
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
    /// The saved settings and secrets as the sender reads them (a secret that can't be decrypted counts as missing),
    /// whether email is set up and reaches anyone, and how each channel's latest alert went.
    /// </summary>
    public static async Task<SecurityAlertStatus> LoadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var config = await SecurityAlertConfig.ReadAsync(services, cancellationToken);
        var settings = config.Settings;
        // Ready only as the mailer would send: set up, with a readable password when it signs in with a user name.
        var mailReady = await IsMailReadyAsync(services.GetRequiredService<Mailer>(), cancellationToken);
        var recipients = await SecurityAlertChannels.RecipientsAsync(db, settings.Email.UserIds, cancellationToken);
        var sending = services.GetRequiredService<SecurityAlertSender>().Sending();
        var last = new Dictionary<AlertChannel, bool?>();
        foreach (var channel in Enum.GetValues<AlertChannel>())
        {
            // Only email has more than one delivery per alert, so only its alerts can be part done.
            last[channel] = await LastDeliveredAsync(db, SecurityAlertChannels.Name(channel), channel == AlertChannel.Email ? sending : [], cancellationToken);
        }

        return From(settings, mailReady, recipients.Count,
            !string.IsNullOrEmpty(config.WebhookUrl), !string.IsNullOrEmpty(config.WebhookSecret), !string.IsNullOrEmpty(config.NtfyTopic),
            channel => last[channel]);
    }

    private static async Task<bool> IsMailReadyAsync(Mailer mailer, CancellationToken cancellationToken)
    {
        try
        {
            return (await mailer.ReadServerAsync(cancellationToken)).Problem is null;
        }
        catch (System.Text.Json.JsonException)
        {
            // The email settings can't be read. Their page says so.
            return false;
        }
    }

    /// <summary>
    /// Whether the channel's latest alert arrived everywhere it went, or null if nothing went through it yet. Email
    /// records a row per admin, so every row of an alert counts (by its id; rows from before alerts had one, by their
    /// time). An alert still <paramref name="sending"/> with no failure so far says nothing yet, so the one before it
    /// decides. Whole alerts are read, newest first, until one decides.
    /// </summary>
    internal static async Task<bool?> LastDeliveredAsync(HomePortDb db, string channel, IReadOnlySet<Guid> sending, CancellationToken cancellationToken)
    {
        var rows = db.SecurityAlertDeliveries.AsNoTracking().Where(delivery => delivery.Channel == channel);
        var passed = new List<Guid>();
        while (true)
        {
            var newest = await rows
                .Where(delivery => delivery.AlertId == null || !passed.Contains(delivery.AlertId.Value))
                .OrderByDescending(delivery => delivery.Time).ThenByDescending(delivery => delivery.Id)
                .Select(delivery => new { delivery.AlertId, delivery.Time })
                .FirstOrDefaultAsync(cancellationToken);
            if (newest is null)
            {
                return null;
            }

            if (newest.AlertId is not { } id)
            {
                return await rows.Where(delivery => delivery.AlertId == null && delivery.Time == newest.Time).AllAsync(delivery => delivery.Delivered, cancellationToken);
            }

            if (await rows.AnyAsync(delivery => delivery.AlertId == id && !delivery.Delivered, cancellationToken))
            {
                return false;
            }

            if (!sending.Contains(id))
            {
                return true;
            }

            passed.Add(id);
        }
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    // "email", "email and ntfy", "email, webhook and ntfy".
    private static string List(List<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];
}
