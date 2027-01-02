using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>How long to wait before each retry of a failed delivery. Tests register their own.</summary>
internal sealed record SecurityAlertRetry(IReadOnlyList<TimeSpan> Delays)
{
    public static SecurityAlertRetry Default { get; } = new([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)]);

    /// <summary>How long a delivery that couldn't be prepared or recorded (a settings or database read or write) waits to try again.</summary>
    public TimeSpan Recover { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Delivers queued alerts in the background through every channel that's on. Each channel has a line and workers of its
/// own, so a mail server that hangs never holds up a webhook, nor the other way round. In each line urgent alerts
/// (<see cref="IsUrgent"/>) go first, new ones before their retries and both before anything else, new or retried. So
/// nothing waits for ever, what has waited longest is passed over at most <see cref="PassOver"/> times in a row.
/// <para>
/// An alert keeps its place among the <see cref="Capacity"/> until every channel is done with it, and urgent ones have
/// <see cref="Reserved"/> places a flood of anything else can't take. Those no switch turns off
/// (<see cref="SecurityAlert.Always"/>), protection turned off and backup restores have <see cref="OwnCapacity"/> more
/// places of their own, and new admins <see cref="NewAdminCapacity"/>, so they're in every channel's line at once, however
/// much one channel has left to do. An alert that doesn't fit is counted, never anyone held up, and the count goes out as
/// one summary as soon as there's room again.
/// </para>
/// <para>
/// When its turn comes, a channel reads the settings and secrets once (<see cref="SecurityAlertConfig"/>) and every retry
/// uses that same snapshot. Email goes to each of the chosen admins' addresses separately, so only the addresses that failed are
/// retried and audited. A
/// retry waits for its backoff without taking a worker and then in line like a new alert, so a failing channel never
/// holds up other alerts, nor a pile of due retries an urgent one. Every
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

    /// <summary>
    /// Places on top of <see cref="Capacity"/> for <see cref="SecurityAlert.Always"/> alerts, protection turned off and
    /// backup restores. They use these first and the others once these are full. An app made public isn't among them: one
    /// import can make any number of apps public, which would leave no place for the rest.
    /// </summary>
    public const int OwnCapacity = 50;

    /// <summary>How many of the <see cref="OwnCapacity"/> only urgent ones may take.</summary>
    public const int OwnReserved = 20;

    /// <summary>
    /// Places on top of those for new admins alone, used before the shared ones. An admin can repeat many of the alerts in
    /// the <see cref="OwnCapacity"/> places (new recovery codes, tokens), and one group mapping can make many admins, so
    /// neither may take the other's.
    /// </summary>
    public const int NewAdminCapacity = 20;

    private const string HeldBackKey = "held-back";

    public const string FailedAction = "alerts.delivery-failed";

    /// <summary>How many alerts each channel delivers at once.</summary>
    internal const int Parallel = 4;

    /// <summary>How many starts in a row may go ahead of the work that has waited longest in the same channel's line.</summary>
    internal const int PassOver = 8;

    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private readonly Dictionary<AlertChannel, Line> _lines = Enum.GetValues<AlertChannel>().ToDictionary(channel => channel, _ => new Line());
    private readonly SemaphoreSlim _copying = new(Parallel, Parallel);
    private readonly Dictionary<Guid, Open> _open = [];
    private readonly Dictionary<SecurityEvent, int> _heldBack = [];
    private readonly HashSet<Guid> _tests = [];
    private readonly Lock _lock = new();
    private long _version;
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>
    /// Alerts that must never wait behind a flood: a new admin, protection being turned off, an app made public, a backup
    /// restore, and failed sign-ins or a lockout of an Admin or Co-Admin.
    /// </summary>
    public static bool IsUrgent(SecurityAlert alert) => IsUrgentKind(alert.Event) || alert.Privileged;

    private static bool IsUrgentKind(SecurityEvent kind) => kind is SecurityEvent.NewAdmin or SecurityEvent.ProtectionOff or SecurityEvent.AppPublic or SecurityEvent.BackupRestore;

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

            HoldBack(alert);
            return false;
        }
    }

    /// <summary>
    /// Queues <paramref name="alert"/> only when there's a place for it, without counting it as held back: a Logbook
    /// critical alert waits and is tried again (docs/logbook-events.md §9).
    /// </summary>
    public bool TryQueueWhenRoom(SecurityAlert alert)
    {
        lock (_lock)
        {
            FlushHeldBack();
            return TryEnqueue(alert);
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
    /// The ids of the alerts whose deliveries aren't all recorded yet: the pending ones and the tests being sent
    /// (<see cref="TestStarted"/>), so the status doesn't judge one by the admins it reached first.
    /// </summary>
    public HashSet<Guid> Sending()
    {
        lock (_lock)
        {
            return [.. _open.Keys, .. _tests];
        }
    }

    /// <summary>A test alert is being sent to its channel's recipients one by one, outside the queue, until <see cref="TestFinished"/>.</summary>
    public void TestStarted(Guid id)
    {
        lock (_lock)
        {
            _tests.Add(id);
        }
    }

    public void TestFinished(Guid id)
    {
        lock (_lock)
        {
            _tests.Remove(id);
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

    /// <summary>How many deliveries, first tries and due retries, wait for a worker in all lines together (for tests).</summary>
    internal int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _lines.Values.Sum(line => line.Count);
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

    /// <summary>
    /// Takes up what a previous run left unfinished (from the watcher's checkpoint). The alerts come before the held-back
    /// summary: each had a place, so all of them fit again, and the summary only goes in if there's still room after them.
    /// One that doesn't fit, because others were queued before this, is counted, unless the Logbook sends it again itself.
    /// </summary>
    public void Restore(IEnumerable<SecurityAlert> pending, IReadOnlyDictionary<SecurityEvent, int> heldBack)
    {
        lock (_lock)
        {
            foreach (var (kind, count) in heldBack)
            {
                _heldBack[kind] = _heldBack.GetValueOrDefault(kind) + count;
                _version++;
            }

            foreach (var alert in pending.OrderByDescending(IsUrgent).Where(alert => !_open.ContainsKey(alert.Id)))
            {
                // Urgent ones come first here, so the others may find more than their share taken: only the total counts.
                var place = PlaceFor(alert);
                if (place != Place.Shared || Taken(Place.Shared) < Capacity)
                {
                    Enqueue(alert, place);
                }
                else if (!Logbook.LogbookNotifier.SendsAgain(alert))
                {
                    HoldBack(alert);
                }
            }

            FlushHeldBack();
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
        var place = PlaceFor(alert);
        if (place == Place.Shared && Taken(Place.Shared) >= (IsUrgent(alert) ? Capacity : Capacity - Reserved))
        {
            return false;
        }

        Enqueue(alert, place);
        return true;
    }

    // Counts one with no place for the summary. Under _lock.
    private void HoldBack(SecurityAlert alert)
    {
        if (_heldBack.Count == 0)
        {
            LogQueueFull(logger, SecurityAlert.Key(alert.Event));
        }

        _heldBack[alert.Event] = _heldBack.GetValueOrDefault(alert.Event) + alert.Count;
        _version++;
    }

    // The place it takes: one kept for its sort while there is one, else a shared one (which may be full). The held-back
    // summary has the event of what it counts, but only ever takes a shared place. Under _lock.
    private Place PlaceFor(SecurityAlert alert)
    {
        if (alert.ThrottleKey == HeldBackKey)
        {
            return Place.Shared;
        }

        if (alert.Event == SecurityEvent.NewAdmin)
        {
            return Taken(Place.NewAdmin) < NewAdminCapacity ? Place.NewAdmin : Place.Shared;
        }

        return (alert.Always || alert.Event is SecurityEvent.ProtectionOff or SecurityEvent.BackupRestore) && Taken(Place.Own) < OwnCapacity &&
            (IsUrgent(alert) || _open.Values.Count(open => open.Place == Place.Own && !IsUrgent(open.Alert)) < OwnCapacity - OwnReserved)
                ? Place.Own
                : Place.Shared;
    }

    // Under _lock.
    private int Taken(Place place) => _open.Values.Count(open => open.Place == place);

    // Under _lock.
    private void Enqueue(SecurityAlert alert, Place place)
    {
        var open = _open[alert.Id] = new Open(alert) { Place = place };
        _version++;
        foreach (var (channel, line) in _lines)
        {
            line.Enqueue(alert, retry: false, stopping => BeginAsync(open, channel, stopping));
        }
    }

    // One alert for everything that didn't fit, once the flood has drained enough for ordinary alerts to fit again.
    // Under _lock.
    private void FlushHeldBack()
    {
        if (_heldBack.Count == 0 || Taken(Place.Shared) >= Capacity - Reserved)
        {
            return;
        }

        var total = _heldBack.Values.Sum();
        var kinds = string.Join(", ", _heldBack.OrderBy(pair => pair.Key).Select(pair => $"{pair.Value} {SecurityAlert.Words(pair.Key).ToLowerInvariant()}"));
        var kind = _heldBack.Keys.Any(IsUrgentKind)
            ? _heldBack.Keys.First(IsUrgentKind)
            : _heldBack.Keys.Min();
        var summary = new SecurityAlert(kind, $"{total} security alerts held back",
            $"Too many alerts came at once, so these weren't sent one by one: {kinds}. The audit log has each event.",
            time.GetUtcNow().UtcDateTime, HeldBackKey) { Count = total };
        if (TryEnqueue(summary))
        {
            _heldBack.Clear();
            _version++;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.WhenAll(_lines.Values.Select(line => WorkAsync(line, stoppingToken)));
    }

    private async Task WorkAsync(Line line, CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                // A worker first, then the work: whatever is urgent by then goes before the rest.
                await line.Running.WaitAsync(stoppingToken);
                await line.Available.WaitAsync(stoppingToken);
                Work work;
                lock (_lock)
                {
                    work = line.Dequeue();
                    FlushHeldBack();
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await work.Run(stoppingToken);
                    }
                    finally
                    {
                        line.Running.Release();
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
    /// finishes once every channel has. For callers that want to wait for it (tests); the queue doesn't. Retries wait in
    /// line, so they need the sender started.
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
            }
        }

        await Task.WhenAll(_lines.Keys.Select(channel => BeginAsync(open, channel, cancellationToken)));
        await open.Done.Task.WaitAsync(cancellationToken);
    }

    // Makes the alert's jobs for one channel (none when it's off) and tries each once; retries are scheduled without
    // holding the worker. When making them fails (a settings or database read), the alert stays pending and that channel
    // is prepared again later.
    private async Task BeginAsync(Open open, AlertChannel channel, CancellationToken cancellationToken)
    {
        List<Job> jobs;
        try
        {
            jobs = await PrepareAsync(open, channel, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogTryAgain(logger, exception.GetType().Name);
            _ = LaterAsync(retry.Recover, channel, open.Alert, stopping => BeginAsync(open, channel, stopping));
            return;
        }

        lock (_lock)
        {
            open.Left += jobs.Count;
        }

        // The channel itself: from here on its jobs count.
        PartDone(open);
        await Task.WhenAll(jobs.Where(job => !job.IsCopy).Select(job => AttemptAsync(job, cancellationToken)));
        var copies = jobs.Where(job => job.IsCopy).ToList();
        if (copies.Count > 0)
        {
            _ = SendCopiesAsync(copies);
        }
    }

    // Emails to admins' further addresses, after everything else and without a worker: however long the list is, it never
    // holds up another alert.
    private async Task SendCopiesAsync(List<Job> jobs)
    {
        var stopping = _stopping;
        try
        {
            foreach (var job in jobs)
            {
                await _copying.WaitAsync(stopping);
                try
                {
                    await AttemptAsync(job, stopping);
                }
                finally
                {
                    _copying.Release();
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    // Reads the settings and secrets once and makes the channel's job, for email one per admin address, leaving out those
    // already recorded for this alert (Target): after a restart only what wasn't finished is sent.
    private async Task<List<Job>> PrepareAsync(Open open, AlertChannel channel, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var config = await SecurityAlertConfig.ReadAsync(scope.ServiceProvider, cancellationToken);
        if (!SecurityAlertChannels.Enabled(config.Settings).Contains(channel))
        {
            return [];
        }

        var done = await db.SecurityAlertDeliveries.AsNoTracking()
            .Where(d => d.AlertId == open.Alert.Id && d.Target != null)
            .Select(d => d.Target!)
            .ToListAsync(cancellationToken);
        var jobs = new List<Job>();
        if (channel != AlertChannel.Email)
        {
            jobs.Add(new Job(open, channel, null, config));
        }
        else
        {
            var recipients = await SecurityAlertChannels.RecipientsAsync(db, config.Settings.Email.UserIds, cancellationToken);
            jobs.AddRange(recipients.Count == 0 ? [new Job(open, channel, null, config)] : recipients.Select(to => new Job(open, channel, to, config)));
        }

        // An earlier version recorded its one email per admin as "email:<user id>": that was their first address.
        return [.. jobs.Where(job => !done.Contains(job.Target, StringComparer.Ordinal) &&
            !(job.Recipient is { First: true } to && done.Contains(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"email:{to.UserId}"), StringComparer.Ordinal)))];
    }

    // One try of one job, then its outcome recorded; the job is done once that's recorded. A send that failed and may be
    // retried waits for its backoff. A database read or write that failed (the recipient check, the email settings, the
    // record) is tried again later, and a delivery that already went out is then only recorded, never sent again.
    private async Task AttemptAsync(Job job, CancellationToken cancellationToken)
    {
        try
        {
            if (job.Outcome is null && await TryAsync(job, cancellationToken) is { } backoff)
            {
                _ = AgainAsync(backoff, job);
                return;
            }

            var (result, audit) = job.Outcome!.Value;
            await RecordAsync(scopes, time, job.Channel, job.Open.Alert, result, job.Attempts, audit, job.Target, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogTryAgain(logger, exception.GetType().Name);
            _ = AgainAsync(retry.Recover, job);
            return;
        }

        PartDone(job.Open);
    }

    // Copies are retried among copies too, so they never take a worker new alerts wait for.
    private Task AgainAsync(TimeSpan delay, Job job) => job.IsCopy
        ? CopyLaterAsync(delay, job)
        : LaterAsync(delay, job.Channel, job.Open.Alert, stopping => AttemptAsync(job, stopping));

    // Sends the job once, unless its admin may no longer get alerts, and sets its outcome; returns the backoff instead
    // when the try failed and may be retried.
    private async Task<TimeSpan?> TryAsync(Job job, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (job.Recipient is { } recipient &&
            !await SecurityAlertChannels.IsStillRecipientAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), recipient, cancellationToken))
        {
            // Demoted, disabled, locked or a new address since: dropped without sending.
            job.Outcome = (new ChannelResult(false, $"Not sent: {Mail.MailAddresses.Mask(recipient.Address)} is no longer an Admin to email", false), false);
            return null;
        }

        // Reading the email settings and password isn't a try: when it fails, the job waits for Recover like a failed
        // recipient check and keeps every try for sending.
        var channels = scope.ServiceProvider.GetRequiredService<SecurityAlertChannels>();
        var mail = job.Recipient is null ? null : await channels.ReadMailAsync(cancellationToken);
        job.Attempts++;
        ChannelResult result;
        try
        {
            result = await channels.SendAsync(job.Channel, job.Open.Alert, job.Config, job.Recipient?.Address, mail, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Counted as a failed try, so it's retried like one and, in the end, recorded.
            LogDeliveryCrashed(logger, exception.GetType().Name);
            result = new(false, $"Failed ({exception.GetType().Name})", Retry: true);
        }

        if (!result.Delivered && result.Retry && job.Attempts <= retry.Delays.Count)
        {
            return retry.Delays[job.Attempts - 1];
        }

        job.Outcome = (result, !result.Delivered);
        return null;
    }

    // Waits out the delay without a worker, then in the channel's line for one. Stopping leaves the alert pending, so the checkpoint
    // keeps it for the next run.
    private async Task LaterAsync(TimeSpan delay, AlertChannel channel, SecurityAlert alert, Func<CancellationToken, Task> run)
    {
        try
        {
            await Task.Delay(delay, time, _stopping);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return;
        }

        lock (_lock)
        {
            _lines[channel].Enqueue(alert, retry: true, run);
        }
    }

    private async Task CopyLaterAsync(TimeSpan delay, Job job)
    {
        var stopping = _stopping;
        try
        {
            await Task.Delay(delay, time, stopping);
            await SendCopiesAsync([job]);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private void PartDone(Open open)
    {
        lock (_lock)
        {
            if (--open.Left > 0)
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

    /// <summary>
    /// Lists a delivery for the page and, when <paramref name="audit"/>, audits its failure. They go
    /// after 30 days (<see cref="PruneAsync"/>). With a <paramref name="target"/> (one job of a queued alert) it's recorded once, however often this is called,
    /// and marks that job done for the alert after a restart.
    /// </summary>
    internal static async Task RecordAsync(
        IServiceScopeFactory scopes, TimeProvider time, AlertChannel channel, SecurityAlert alert, ChannelResult result, int attempts, bool audit, string? target,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        if (target is not null && await db.SecurityAlertDeliveries.AnyAsync(d => d.AlertId == alert.Id && d.Target == target, cancellationToken))
        {
            return;
        }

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
            AlertId = alert.Id,
            Target = target,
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
    }

    /// <summary>Deletes deliveries older than 30 days, counted from <paramref name="from"/>.</summary>
    internal static async Task<int> PruneAsync(HomePortDb db, TimeProvider time, DateTime from, CancellationToken cancellationToken)
    {
        var cutoff = from - Keep;
        var undatedUpTo = await UndatedEntries.UpToAsync(db, time, "alerts", db.SecurityAlertDeliveries.Where(d => d.Time < UndatedEntries.First).Select(d => d.Id), from, Keep, cancellationToken);
        return await db.SecurityAlertDeliveries.Where(d => d.Time < cutoff && (d.Time >= UndatedEntries.First || d.Id <= undatedUpTo)).ExecuteDeleteAsync(cancellationToken);
    }

    // Something that waits for a worker, numbered in the order it came.
    private sealed record Work(long Order, Func<CancellationToken, Task> Run);

    // What waits for one channel's workers. Everything but the semaphores is used under the sender's _lock.
    private sealed class Line
    {
        // First queue first: new urgent alerts, urgent retries, everything else.
        private readonly Queue<Work>[] _queues = [new(), new(), new()];
        private long _order;
        private int _passedOver;

        public SemaphoreSlim Available { get; } = new(0);

        public SemaphoreSlim Running { get; } = new(Parallel, Parallel);

        public int Count => _queues.Sum(queue => queue.Count);

        public void Enqueue(SecurityAlert alert, bool retry, Func<CancellationToken, Task> run)
        {
            _queues[!IsUrgent(alert) ? 2 : retry ? 1 : 0].Enqueue(new Work(_order++, run));
            Available.Release();
        }

        // From the first queue with something in it, unless what has waited longest was passed over often enough. Only
        // with something waiting.
        public Work Dequeue()
        {
            var waiting = _queues.Where(queue => queue.Count > 0).ToList();
            var oldest = waiting.MinBy(queue => queue.Peek().Order)!;
            var next = _passedOver < PassOver ? waiting[0] : oldest;
            _passedOver = next == oldest ? 0 : _passedOver + 1;
            return next.Dequeue();
        }
    }

    private enum Place
    {
        /// <summary>One of the <see cref="Capacity"/>.</summary>
        Shared,

        /// <summary>One of the <see cref="OwnCapacity"/>.</summary>
        Own,

        /// <summary>One of the <see cref="NewAdminCapacity"/>.</summary>
        NewAdmin,
    }

    // An alert between being queued and every channel being done with it.
    private sealed class Open(SecurityAlert alert)
    {
        public SecurityAlert Alert { get; } = alert;

        public Place Place { get; init; }

        /// <summary>What isn't done yet: every channel until its jobs are made, then those jobs.</summary>
        public int Left { get; set; } = Enum.GetValues<AlertChannel>().Length;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One channel (one admin address, for email) of one alert, with the settings and secrets it was started with.
    private sealed class Job(Open open, AlertChannel channel, EmailRecipient? recipient, SecurityAlertConfig config)
    {
        public Open Open { get; } = open;

        public AlertChannel Channel { get; } = channel;

        public EmailRecipient? Recipient { get; } = recipient;

        public SecurityAlertConfig Config { get; } = config;

        /// <summary>An email to one of an admin's further addresses.</summary>
        public bool IsCopy => Recipient is { First: false };

        /// <summary>
        /// Which job of the alert this is, as recorded: <c>webhook</c>, <c>ntfy</c>, <c>email</c>, or for an address
        /// <c>email:&lt;user id&gt;:&lt;its hash&gt;</c>, the same whether or not it's the primary one by then.
        /// </summary>
        public string Target => Recipient is { } to
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"email:{to.UserId}:{Hash(to.Address)}")
            : SecurityAlertChannels.Name(Channel);

        private static string Hash(string address) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address.ToLowerInvariant())))[..16];

        public int Attempts { get; set; }

        /// <summary>How it ended (and whether to audit it), once it has; set before it's recorded, so a failed record never sends again.</summary>
        public (ChannelResult Result, bool Audit)? Outcome { get; set; }
    }
    [LoggerMessage(EventId = 2111, Level = LogLevel.Warning, Message = "The security alert queue is full; a {Event} alert and any more until there is room are counted into one summary")]
    private static partial void LogQueueFull(ILogger logger, string @event);

    [LoggerMessage(EventId = 2112, Level = LogLevel.Error, Message = "Delivering a security alert failed ({Exception})")]
    private static partial void LogDeliveryCrashed(ILogger logger, string exception);

    [LoggerMessage(EventId = 2113, Level = LogLevel.Warning, Message = "Couldn't prepare a security alert or record its delivery ({Exception}); it stays pending and is tried again shortly")]
    private static partial void LogTryAgain(ILogger logger, string exception);
}
