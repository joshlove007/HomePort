using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>How long to wait before each retry of a failed delivery. Tests register their own.</summary>
internal sealed record SecurityAlertRetry(IReadOnlyList<TimeSpan> Delays)
{
    public static SecurityAlertRetry Default { get; } = new([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)]);
}

/// <summary>
/// Delivers queued alerts in the background through every channel that's on, a few at a time. Urgent alerts
/// (<see cref="IsUrgent"/>) have a queue of their own that is always read first, and <see cref="Reserved"/> places a
/// flood of anything else can't take. An alert that doesn't fit is counted, never anyone held up, and the count goes out
/// as one summary as soon as there's room again.
/// <para>
/// Each delivery reads the settings and secrets once (<see cref="SecurityAlertConfig"/>) and every retry uses that same
/// snapshot. Email goes to each chosen admin separately, so only the addresses that failed are retried and audited. A
/// retry waits for its backoff without taking a worker, so a failing channel never holds up other alerts. Every
/// delivery is listed for the Security alerts page; one that failed for good is audited too (channel and reason, no
/// payload). Alerts not finished yet (<see cref="Pending"/>) and the held-back count are saved with the watcher's
/// checkpoint and sent again after a restart.
/// </para>
/// </summary>
internal sealed partial class SecurityAlertSender(
    IServiceScopeFactory scopes, TimeProvider time, SecurityAlertRetry retry, ILogger<SecurityAlertSender> logger) : BackgroundService
{
    public const int Capacity = 100;

    /// <summary>Places only <see cref="IsUrgent"/> alerts (and the held-back summary) may take.</summary>
    public const int Reserved = 20;

    public const string FailedAction = "alerts.delivery-failed";

    private const int Parallel = 4;
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private readonly Queue<SecurityAlert> _urgent = new();
    private readonly Queue<SecurityAlert> _normal = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly SemaphoreSlim _running = new(Parallel, Parallel);
    private readonly Dictionary<Guid, Open> _open = [];
    private readonly Dictionary<SecurityEvent, int> _heldBack = [];
    private readonly Lock _lock = new();
    private long _version;
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>
    /// Alerts that must never wait behind a flood: a new admin, protection being turned off, and failed sign-ins or a
    /// lockout of an Admin or Co-Admin.
    /// </summary>
    public static bool IsUrgent(SecurityAlert alert) => alert.Event is SecurityEvent.NewAdmin or SecurityEvent.ProtectionOff || alert.Privileged;

    /// <summary>
    /// Queues <paramref name="alert"/>. False when there's no place for it: it's then counted for the held-back summary
    /// (logged once per burst).
    /// </summary>
    public bool TryQueue(SecurityAlert alert)
    {
        lock (_lock)
        {
            FlushHeldBack();
            if (TryEnqueue(alert))
            {
                return true;
            }

            if (_heldBack.Count == 0)
            {
                LogQueueFull(logger, SecurityAlert.Key(alert.Event));
            }

            _heldBack[alert.Event] = _heldBack.GetValueOrDefault(alert.Event) + alert.Count;
            _version++;
            return false;
        }
    }

    /// <summary>Alerts queued or being delivered (retries included), for the watcher's checkpoint. No secrets in them.</summary>
    public List<SecurityAlert> Pending()
    {
        lock (_lock)
        {
            return [.. _open.Values.Select(open => open.Alert)];
        }
    }

    /// <summary>
    /// Goes up whenever the pending alerts or the held-back count change (an alert queued or finished), so the
    /// watcher knows its checkpoint is out of date: one still listing a delivered alert would send it again after a crash.
    /// </summary>
    public long PendingVersion
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    /// <summary>Completes once <paramref name="id"/> is no longer pending (delivered, failed for good, or never queued).</summary>
    internal Task FinishedAsync(Guid id)
    {
        lock (_lock)
        {
            return _open.TryGetValue(id, out var open) ? open.Done.Task : Task.CompletedTask;
        }
    }

    /// <summary>
    /// What the watcher's checkpoint saves, read under one lock so it's consistent: an alert is either still pending
    /// or counted as held back (or in the summary that replaced the count), never neither. <see cref="PendingVersion"/>
    /// at that moment comes with it.
    /// </summary>
    public (long Version, List<SecurityAlert> Pending, Dictionary<SecurityEvent, int> HeldBack) Checkpoint()
    {
        lock (_lock)
        {
            return (_version, [.. _open.Values.Select(open => open.Alert)], new(_heldBack));
        }
    }

    /// <summary>Takes up what a previous run left unfinished (from the watcher's checkpoint).</summary>
    public void Restore(IEnumerable<SecurityAlert> pending, IReadOnlyDictionary<SecurityEvent, int> heldBack)
    {
        lock (_lock)
        {
            foreach (var (kind, count) in heldBack)
            {
                _heldBack[kind] = _heldBack.GetValueOrDefault(kind) + count;
                _version++;
            }
        }

        foreach (var alert in pending.OrderByDescending(IsUrgent))
        {
            TryQueue(alert);
        }
    }

    // Under _lock.
    private bool TryEnqueue(SecurityAlert alert)
    {
        if (_open.ContainsKey(alert.Id))
        {
            return true;
        }

        // Every alert not finished counts, queued, being sent or waiting to retry, so a receiver that fails fast can't let
        // pending work grow without bound.
        var urgent = IsUrgent(alert);
        if (_open.Count >= (urgent ? Capacity : Capacity - Reserved))
        {
            return false;
        }

        (urgent ? _urgent : _normal).Enqueue(alert);
        _open[alert.Id] = new Open(alert);
        _version++;
        _available.Release();
        return true;
    }

    // One alert for everything that didn't fit, once the flood has drained enough for ordinary alerts to fit again.
    // Under _lock.
    private void FlushHeldBack()
    {
        if (_heldBack.Count == 0 || _open.Count >= Capacity - Reserved)
        {
            return;
        }

        var total = _heldBack.Values.Sum();
        var kinds = string.Join(", ", _heldBack.OrderBy(pair => pair.Key).Select(pair => $"{pair.Value} {SecurityAlert.Words(pair.Key).ToLowerInvariant()}"));
        var kind = _heldBack.Keys.Any(k => k is SecurityEvent.NewAdmin or SecurityEvent.ProtectionOff)
            ? _heldBack.Keys.First(k => k is SecurityEvent.NewAdmin or SecurityEvent.ProtectionOff)
            : _heldBack.Keys.Min();
        var summary = new SecurityAlert(kind, $"{total} security alerts held back",
            $"Too many alerts came at once, so these weren't sent one by one: {kinds}. The audit log has each event.",
            time.GetUtcNow().UtcDateTime, "held-back") { Count = total };
        if (TryEnqueue(summary))
        {
            _heldBack.Clear();
            _version++;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            while (true)
            {
                // A worker first, then the alert: whatever is urgent by then goes before the rest.
                await _running.WaitAsync(stoppingToken);
                await _available.WaitAsync(stoppingToken);
                SecurityAlert alert;
                Open open;
                lock (_lock)
                {
                    alert = _urgent.Count > 0 ? _urgent.Dequeue() : _normal.Dequeue();
                    open = _open[alert.Id];
                    FlushHeldBack();
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await BeginAsync(open, stoppingToken);
                    }
                    finally
                    {
                        _running.Release();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Sends <paramref name="alert"/> through every channel that's on now, with its retries, and records the outcome;
    /// finishes once every channel has. For callers that want to wait for it (tests); the queue doesn't.
    /// </summary>
    public async Task DeliverAsync(SecurityAlert alert, CancellationToken cancellationToken)
    {
        Open open;
        lock (_lock)
        {
            if (!_open.TryGetValue(alert.Id, out open!))
            {
                open = _open[alert.Id] = new Open(alert);
                _version++;
            }        }

        await BeginAsync(open, cancellationToken);
        await open.Done.Task.WaitAsync(cancellationToken);
    }

    // Reads the settings and secrets once, makes one job per channel (per admin for email) and tries each once; retries
    // are scheduled without holding the worker.
    private async Task BeginAsync(Open open, CancellationToken cancellationToken)
    {
        try
        {
            SecurityAlertConfig config;
            var jobs = new List<Job>();
            await using (var scope = scopes.CreateAsyncScope())
            {
                config = await SecurityAlertConfig.ReadAsync(scope.ServiceProvider, cancellationToken);
                foreach (var channel in SecurityAlertChannels.Enabled(config.Settings))
                {
                    if (channel != AlertChannel.Email)
                    {
                        jobs.Add(new Job(open, channel, null, config));
                        continue;
                    }

                    var recipients = await SecurityAlertChannels.RecipientsAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), config.Settings.Email.UserIds, cancellationToken);
                    jobs.AddRange(recipients.Count == 0 ? [new Job(open, channel, null, config)] : recipients.Select(to => new Job(open, channel, to, config)));
                }
            }

            lock (_lock)
            {
                open.Jobs = jobs.Count;
            }

            if (jobs.Count == 0)
            {
                Finish(open);
                return;
            }

            await Task.WhenAll(jobs.Select(job => AttemptAsync(job, cancellationToken)));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogDeliveryCrashed(logger, exception.GetType().Name);
            Finish(open);
        }
    }

    private async Task AttemptAsync(Job job, CancellationToken cancellationToken)
    {
        job.Attempts++;
        ChannelResult result;
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (job.Recipient is { } recipient &&
                !await SecurityAlertChannels.IsStillRecipientAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), recipient, cancellationToken))
            {
                // Demoted, disabled, locked or a new address since: dropped without sending.
                await RecordAsync(scopes, time, job.Channel, job.Open.Alert,
                    new ChannelResult(false, $"Not sent: {Mail.MailAddresses.Mask(recipient.Address)} is no longer an Admin to email", false),
                    job.Attempts - 1, audit: false, cancellationToken);
                JobDone(job.Open);
                return;
            }

            result = await scope.ServiceProvider.GetRequiredService<SecurityAlertChannels>()
                .SendAsync(job.Channel, job.Open.Alert, job.Config, job.Recipient?.Address, cancellationToken);
        }

        if (!result.Delivered && result.Retry && job.Attempts <= retry.Delays.Count)
        {
            _ = RetryLaterAsync(job, retry.Delays[job.Attempts - 1]);
            return;
        }

        await RecordAsync(scopes, time, job.Channel, job.Open.Alert, result, job.Attempts, audit: !result.Delivered, cancellationToken);
        JobDone(job.Open);
    }

    // Waits out the backoff without a worker, then takes one for the next try. Stopping leaves the alert pending, so the
    // checkpoint keeps it for the next run.
    private async Task RetryLaterAsync(Job job, TimeSpan delay)
    {
        var stopping = _stopping;
        try
        {
            await Task.Delay(delay, time, stopping);
            await _running.WaitAsync(stopping);
            try
            {
                await AttemptAsync(job, stopping);
            }
            finally
            {
                _running.Release();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogDeliveryCrashed(logger, exception.GetType().Name);
            JobDone(job.Open);
        }
    }

    private void JobDone(Open open)
    {
        lock (_lock)
        {
            if (--open.Jobs > 0)
            {
                return;
            }
        }

        Finish(open);
    }

    private void Finish(Open open)
    {
        lock (_lock)
        {
            if (_open.Remove(open.Alert.Id))
            {
                _version++;
                // Room again: what didn't fit goes out as its summary now, not only when something new comes along.
                FlushHeldBack();
            }
        }

        open.Done.TrySetResult();
    }

    /// <summary>Lists a delivery for the page and, when <paramref name="audit"/>, audits its failure. Deliveries older than 30 days go.</summary>
    internal static async Task RecordAsync(
        IServiceScopeFactory scopes, TimeProvider time, AlertChannel channel, SecurityAlert alert, ChannelResult result, int attempts, bool audit, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        var detail = result.Detail.Length > 200 ? result.Detail[..200] : result.Detail;
        db.SecurityAlertDeliveries.Add(new SecurityAlertDelivery
        {
            Time = now,
            Event = SecurityAlert.Key(alert.Event),
            Title = alert.Title.Length > 200 ? alert.Title[..200] : alert.Title,
            Channel = SecurityAlertChannels.Name(channel),
            Delivered = result.Delivered,
            Attempts = attempts,
            Detail = detail,
        });
        if (audit)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                Action = FailedAction,
                Detail = $"{SecurityAlertChannels.Words(channel)}, {SecurityAlert.Words(alert.Event).ToLowerInvariant()} alert: {detail} " +
                         $"after {attempts.ToString(System.Globalization.CultureInfo.InvariantCulture)} attempt(s)",
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        var cutoff = now - Keep;
        await db.SecurityAlertDeliveries.Where(d => d.Time < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    // An alert between being queued and every channel being done with it.
    private sealed class Open(SecurityAlert alert)
    {
        public SecurityAlert Alert { get; } = alert;

        public int Jobs { get; set; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One channel (one admin, for email) of one alert, with the settings and secrets it was started with.
    private sealed class Job(Open open, AlertChannel channel, EmailRecipient? recipient, SecurityAlertConfig config)
    {
        public Open Open { get; } = open;

        public AlertChannel Channel { get; } = channel;

        public EmailRecipient? Recipient { get; } = recipient;

        public SecurityAlertConfig Config { get; } = config;

        public int Attempts { get; set; }
    }

    [LoggerMessage(EventId = 2111, Level = LogLevel.Warning, Message = "The security alert queue is full; a {Event} alert and any more until there is room are counted into one summary")]
    private static partial void LogQueueFull(ILogger logger, string @event);

    [LoggerMessage(EventId = 2112, Level = LogLevel.Error, Message = "Delivering a security alert failed ({Exception})")]
    private static partial void LogDeliveryCrashed(ILogger logger, string exception);
}
