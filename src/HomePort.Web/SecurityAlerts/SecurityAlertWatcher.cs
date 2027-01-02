using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Backups;
using HomePort.Web.Gate;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// Reads what happened since its last look and raises alerts for it, every few seconds in the background: new audit
/// entries in order (<see cref="AuditAlerts"/>: sign-ins, admins made, the gate switched, ...), and then, as a fallback
/// for changes no entry describes, accounts that joined the Admin or Co-Admin group, directory or app sign-on settings
/// saved with weaker TLS, and the built-in gate switched off. Nothing on the request path waits for it. Alerts pass the
/// <see cref="SecurityAlertThrottle"/> and go to the <see cref="SecurityAlertSender"/>'s queue.
/// </summary>
internal sealed partial class SecurityAlertWatcher(
    IServiceScopeFactory scopes, TimeProvider time, HomePortOptions options, SecurityAlertThrottle throttle, SecurityAlertSender sender,
    ILogger<SecurityAlertWatcher> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    public const int BatchSize = 500;

    // Entries older than this when HomePort catches up after being stopped move the cursor on without alerting.
    private static readonly TimeSpan CatchUpLimit = TimeSpan.FromDays(1);
    private static readonly TimeSpan CursorWriteInterval = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

    // Failed sign-ins counted again at a start are read this many at a time.
    private const int RecountPage = 1_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private FailedSignInCounter _failures = new();

    private SecurityAlertState? _state;
    private DateTime _stateWritten;

    // The sender's PendingVersion the checkpoint was last saved with.
    private long _pendingSaved = -1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ScanAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogScanFailed(logger, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// One look: returns the alerts it raised (after the throttle), which are queued when a channel is on, urgent ones
    /// first. The first look after a fresh install only notes where things stand. A look that fails part way still
    /// queues what it raised and moves the cursor only past the entries it finished, so the next look neither loses nor
    /// repeats an alert. The checkpoint saved afterwards holds what's still waiting to be delivered too.
    /// </summary>
    public async Task<IReadOnlyList<SecurityAlert>> ScanAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var now = time.GetUtcNow().UtcDateTime;
            var settings = await SecurityAlertSettings.LoadAsync(store, cancellationToken);
            if (_state is null && await StartAsync(db, store, settings, now, cancellationToken))
            {
                return [];
            }

            var state = _state!;
            var raised = new List<SecurityAlert>();
            void Raise(SecurityAlert alert)
            {
                if (!alert.Always && !settings.IsOn(alert.Event))
                {
                    return;
                }

                var passed = throttle.TryPass(alert, now, out var extra);
                raised.AddRange(extra);
                if (passed)
                {
                    raised.Add(alert);
                }
            }

            var scan = new ScanContext(db, settings, _failures, Raise, state);
            // The resets that an alert about a new Admin names, by that alert.
            var named = new Dictionary<Guid, IReadOnlyList<long>>();
            var cursor = state.AuditCursor;
            var caughtUp = false;
            DateTime? lastTime = null;
            try
            {
                // The batch and what the fallbacks compare with it, read in one snapshot: a change committed with its
                // entry just after the batch (a failure, then a demotion) is then missing from both, not only from the
                // batch, so the fallbacks never take a role or the gate away before its entry is replayed.
                var (entries, admins, gateOn, tls) = await SettingsSnapshot.ReadAsync(db, async () => (
                    await db.AuditLog.AsNoTracking()
                        .Where(a => a.Id > cursor)
                        .OrderBy(a => a.Id)
                        .Take(BatchSize)
                        .ToListAsync(cancellationToken),
                    await ReadAdminsAsync(db, cancellationToken),
                    await GateOnAsync(store, logger, cancellationToken),
                    await ReadTlsAsync(db, cancellationToken)), cancellationToken);
                foreach (var entry in entries)
                {
                    if (now - entry.Time < CatchUpLimit)
                    {
                        await AuditAlerts.ClassifyAsync(scan, entry, cancellationToken);
                    }
                    else
                    {
                        // Too old to alert on, but the roles and the gate still follow it.
                        await AuditAlerts.ReplayAsync(scan, entry, cancellationToken);
                    }

                    cursor = entry.Id;
                    lastTime = lastTime > entry.Time ? lastTime : entry.Time;
                }

                caughtUp = entries.Count < BatchSize;
                // While working through a backlog the state follows the entries as they happened: the fallbacks still
                // alert at once (a flood of entries mustn't hold back a new admin), but only once caught up may the
                // database as it is now take a role or the gate back, which the next batch may still be judged by.
                scan.StateChanged |= await CheckAdminsAsync(db, state, admins, entries, named, now, caughtUp, Raise, cancellationToken);
                scan.StateChanged |= CheckGate(state, gateOn, entries, now, caughtUp, Raise);
                scan.StateChanged |= CheckTls(state, tls, scan.TlsAlerted, now, Raise);
                // Only once caught up: failures are counted by their own times, and the wall clock would drop the ones
                // the next batch still needs.
                if (caughtUp)
                {
                    _failures.Prune(now, AuditAlerts.FailureWindow(settings));
                }
            }
            finally
            {
                // While working through a backlog, the throttle's windows end by the time of the entries read so far, so
                // the next batch's alerts still fall in them; once caught up, by the clock.
                var clock = caughtUp || lastTime is not { } last || last > now ? now : last;
                // Whatever this look got to: alerts already through the throttle must go out, or they'd be lost.
                AuditAlerts.RaiseFailures(scan.FailureAlerts, clock, Raise);
                AuditAlerts.RaiseEmailChanges(scan.EmailChanges, Raise);
                // A summary is for an event that's still switched on.
                raised.AddRange(throttle.Due(clock, now).Where(alert => alert.Always || settings.IsOn(alert.Event)));
                raised = [.. raised.OrderByDescending(SecurityAlertSender.IsUrgent)];
                foreach (var alert in raised)
                {
                    // One the throttle held back, that found no place or that had no channel hasn't told anybody: its resets then alert by themselves.
                    if (settings.AnyChannel && sender.TryQueue(alert) && named.TryGetValue(alert.Id, out var resets))
                    {
                        state.ToldResets.AddRange(resets);
                    }
                }

                var cursorMoved = cursor != state.AuditCursor;
                state.AuditCursor = cursor;
                state.ToldResets.RemoveAll(id => id <= cursor);
                // Also when deliveries finished (or were queued) since the last save, so the checkpoint never lists an
                // alert that was already sent.
                if (scan.StateChanged || raised.Count > 0 || sender.PendingVersion != _pendingSaved ||
                    (cursorMoved && ClockAhead.HasPassed(CursorWriteInterval, _stateWritten, now)))
                {
                    SaveState(now);
                }
            }

            return raised;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Loads where the last run got to and hands its unfinished deliveries back to the sender. True on a fresh install:
    /// everything until now is the starting point.
    /// </summary>
    private async Task<bool> StartAsync(HomePortDb db, SettingsStore store, SecurityAlertSettings settings, DateTime now, CancellationToken cancellationToken)
    {
        // One snapshot, so the baseline's end of the log and its admins, gate and TLS agree.
        var (last, admins, gateOn, tls) = await SettingsSnapshot.ReadAsync(db, async () => (
            await db.AuditLog.MaxAsync(a => (long?)a.Id, cancellationToken) ?? 0,
            await ReadAdminsAsync(db, cancellationToken),
            await GateOnAsync(store, logger, cancellationToken),
            await ReadTlsAsync(db, cancellationToken)), cancellationToken);
        if (SecurityAlertState.Load(StatePath) is { } saved)
        {
            // A database restored from an older backup: start from its end rather than wait for ids to catch up.
            saved.AuditCursor = Math.Min(saved.AuditCursor, last);
            saved.ToldResets = [.. (saved.ToldResets ?? []).Where(id => id <= last)];
            saved.GateOn ??= gateOn;
            // What was last seen stays the baseline, so a weakening saved while HomePort was stopped still alerts.
            foreach (var (section, json) in tls.Where(t => ReadableTls(t.Section, t.Json) is not null))
            {
                saved.Tls.TryAdd(section, json);
            }

            _failures = await RecountFailuresAsync(db, saved.AuditCursor, AuditAlerts.FailureWindow(settings), now, cancellationToken);
            _state = saved;
            _stateWritten = now;
            sender.Restore(saved.Pending, saved.HeldBack);
            throttle.Restore(saved.Throttle);
            SaveState(now);
            return false;
        }

        _state = new SecurityAlertState
        {
            AuditCursor = last,
            Admins = admins.ToDictionary(u => u.Id, u => u.GroupId),
            AdminNames = admins.ToDictionary(u => u.Id, u => u.Username),
            GateOn = gateOn,
            Tls = tls.Where(t => ReadableTls(t.Section, t.Json) is not null).ToDictionary(t => t.Section, t => t.Json, StringComparer.Ordinal),
        };
        SaveState(now);
        return true;
    }

    /// <summary>
    /// The failed sign-ins counted before a restart aren't kept: they're counted again from the entries before the
    /// cursor that are still within the window of the last one, so failures either side of a restart still add up. The
    /// count is built on its own and only used once every page was read: a start that fails part way and is tried again
    /// never counts a failure twice.
    /// </summary>
    private static async Task<FailedSignInCounter> RecountFailuresAsync(HomePortDb db, long cursor, TimeSpan window, DateTime now, CancellationToken cancellationToken)
    {
        var counted = new FailedSignInCounter();
        var end = await db.AuditLog.AsNoTracking().Where(a => a.Id <= cursor).OrderByDescending(a => a.Id).Select(a => (DateTime?)a.Time).FirstOrDefaultAsync(cancellationToken);
        if (end is not { } until)
        {
            return counted;
        }

        // Every one in the window, a page at a time in order, so no account or address loses failures that still count.
        // An entry from a clock that ran ahead would leave out the real ones before it.
        var since = (ClockAhead.IsAhead(until, now) ? now : until) - window;
        var after = 0L;
        while (true)
        {
            var page = await db.AuditLog.AsNoTracking()
                .Where(a => a.Id > after && a.Id <= cursor && a.Action == "signin.failed" && a.Time > since)
                .OrderBy(a => a.Id)
                .Take(RecountPage)
                .Select(a => new { a.Id, a.Time, a.UserId, a.Detail })
                .ToListAsync(cancellationToken);
            foreach (var failure in page)
            {
                AuditAlerts.CountFailure(counted, failure.UserId, AuditAlerts.AddressKey(AuditAlerts.IpOf(failure.Detail)), failure.Time, window);
            }

            if (page.Count < RecountPage)
            {
                return counted;
            }

            after = page[^1].Id;
        }
    }

    /// <summary>
    /// The fallback for the built-in gate going from on to off without a <c>gate.proxy</c> entry saying so (the config
    /// API, an import): the stored setting (<paramref name="on"/>) against the state the entries left. Returns whether
    /// that state changed. Until <paramref name="caughtUp"/>, a gate that's on now isn't taken as on yet: later entries
    /// may still switch it off.
    /// </summary>
    private static bool CheckGate(SecurityAlertState state, bool on, List<AuditEntry> entries, DateTime now, bool caughtUp, Action<SecurityAlert> raise)
    {
        if (state.GateOn == on || (on && !caughtUp))
        {
            return false;
        }

        if (state.GateOn == true)
        {
            raise(AuditAlerts.GateOff(entries.LastOrDefault(e => e.Action == "gate.proxy"), now));
        }

        state.GateOn = on;
        return true;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // A look still running (it was cancelled with the rest) ends quickly; don't hold up shutdown for long either way.
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            return;
        }

        try
        {
            if (_state is not null)
            {
                SaveState(time.GetUtcNow().UtcDateTime);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private string StatePath => Path.Combine(options.ResolvedDataPath, SecurityAlertState.FileName);

    // The checkpoint: the cursor and snapshots, and what the sender hasn't finished yet, so nothing whose entries the
    // cursor has passed is lost with an in-memory queue.
    private void SaveState(DateTime now)
    {
        try
        {
            // One consistent read; a change after it shows up as a different version on the next look.
            var (version, pending, heldBack) = sender.Checkpoint();
            _state!.Pending = pending;
            _state.HeldBack = heldBack;
            _state.Throttle = throttle.Checkpoint();
            _state.Save(StatePath);
            _stateWritten = now;
            _pendingSaved = version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateNotSaved(logger, exception.GetType().Name);
        }
    }

    /// <summary>
    /// The fallback for accounts that are Admins or Co-Admins now (<paramref name="current"/>) and weren't (or were only
    /// Co-Admins) after this look's entries, however they got there without an entry saying so: an import, a change from
    /// before entries named it. Returns whether the set changed. Until <paramref name="caughtUp"/> it only adds (or
    /// raises) roles: one taken away since may still be what a later entry of the backlog is judged by.
    /// </summary>
    /// <param name="named">Gets the resets that each alert names.</param>
    private static async Task<bool> CheckAdminsAsync(
        HomePortDb db, SecurityAlertState state, List<AdminRow> current, List<AuditEntry> entries, Dictionary<Guid, IReadOnlyList<long>> named, DateTime now, bool caughtUp, Action<SecurityAlert> raise, CancellationToken cancellationToken)
    {
        var added = current.Where(u => !state.Admins.TryGetValue(u.Id, out var before) || before > u.GroupId).ToList();
        foreach (var user in added)
        {
            var (alert, resets) = await AuditAlerts.NewAdminAsync(db, user.Id, user.Username, user.GroupId, ChangedBy(entries, user.Id), now, entry: null, cancellationToken);
            // It reads the whole log, so it can name a reset that the next look comes to.
            named[alert.Id] = resets;
            raise(alert);
        }

        if (!caughtUp)
        {
            foreach (var user in added)
            {
                state.Admins[user.Id] = user.GroupId;
                state.AdminNames[user.Id] = user.Username;
            }

            return added.Count > 0;
        }

        var changed = current.Count != state.Admins.Count || current.Count != state.AdminNames.Count ||
                      current.Any(u => !state.Admins.TryGetValue(u.Id, out var group) || group != u.GroupId || state.AdminNames.GetValueOrDefault(u.Id) != u.Username);
        if (changed)
        {
            state.Admins = current.ToDictionary(u => u.Id, u => u.GroupId);
            state.AdminNames = current.ToDictionary(u => u.Id, u => u.Username);
        }

        return changed;
    }

    // Who the audit entries of this look say changed the account, when one names it ("User 5 'bob'...").
    private static string? ChangedBy(List<AuditEntry> entries, int userId)
    {
        var named = $"User {userId.ToString(System.Globalization.CultureInfo.InvariantCulture)} '";
        var entry = entries.LastOrDefault(e =>
            e.Action is "user.create" or "user.update" or "invite.redeem" or "import.organizr" && e.Detail?.StartsWith(named, StringComparison.Ordinal) == true);
        return entry switch
        {
            null => null,
            { UserId: var by } when by == userId => null,
            { Username: null } => "HomePort",
            _ => AuditAlerts.Name(entry.Username),
        };
    }

    /// <summary>
    /// The fallback for weaker TLS saved without a <see cref="TlsChanges"/> entry (the config API, an import): compares
    /// each watched section as stored now (<paramref name="current"/>) with the one last seen (kept in the checkpoint),
    /// unless an entry of this look already alerted on it (<paramref name="alerted"/>). Returns whether any changed.
    /// </summary>
    private static bool CheckTls(
        SecurityAlertState state, List<(string Section, string Json)> current, HashSet<string> alerted, DateTime now, Action<SecurityAlert> raise)
    {
        var changed = false;
        foreach (var (section, json) in current)
        {
            if (state.Tls.TryGetValue(section, out var before) && before == json)
            {
                continue;
            }

            // Settings that can't be read connect to nothing. What they're repaired to is compared with what was there before.
            if (ReadableTls(section, json) is not { } next)
            {
                continue;
            }

            if (before is not null && !alerted.Contains(section) && ReadableTls(section, before) is { } old &&
                CredentialBindings.WeakensTls(section, old, next))
            {
                raise(AuditAlerts.TlsWeakened(TlsChanges.Label(section), now, section));
            }

            state.Tls[section] = json;
            changed = true;
        }

        return changed;
    }

    // As HomePort reads the section: one that's JSON and still doesn't fit is no connection either.
    private static JsonObject? ReadableTls(string section, string json) => SettingsCheck.CanBeRead(section, json) ? SettingsJson.ParseObject(json) : null;

    /// <summary>Each watched section as stored, or as its defaults when it was never saved.</summary>
    private static async Task<List<(string Section, string Json)>> ReadTlsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var names = TlsChanges.Sections.Select(s => s.Section).ToList();
        var stored = await db.Settings.AsNoTracking().Where(s => names.Contains(s.Name)).ToDictionaryAsync(s => s.Name, s => s.Json, cancellationToken);
        return [.. TlsChanges.Sections.Select(s => (s.Section, stored.TryGetValue(s.Section, out var json) ? json : DefaultsJson(s.Defaults())))];
    }

    private static string DefaultsJson(object defaults) => JsonSerializer.Serialize(defaults, defaults.GetType(), StoredJson);

    private sealed record AdminRow(int Id, string Username, int GroupId);

    // The Admin and Co-Admin accounts as stored now.
    private static Task<List<AdminRow>> ReadAdminsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking()
            .Where(u => u.GroupId <= GroupLevels.CoAdmin)
            .Select(u => new AdminRow(u.Id, u.Username, u.GroupId))
            .ToListAsync(cancellationToken);

    // The gate section as the gate itself reads it (GateConfig.ReloadAsync): one that doesn't fit its class, or holds a
    // null network list or entry, is off, logged rather than stopping every look.
    private static async Task<bool> GateOnAsync(SettingsStore store, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var gate = await store.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
            if (gate.LanNetworks is null || gate.LanNetworks.Any(network => network is null))
            {
                LogGateUnreadable(logger);
                return false;
            }

            return gate.ProxyEnabled;
        }
        catch (JsonException)
        {
            LogGateUnreadable(logger);
            return false;
        }
    }

    [LoggerMessage(EventId = 2103, Level = LogLevel.Error, Message = "The gate settings can't be read; security alerts treat the built-in gate as off")]
    private static partial void LogGateUnreadable(ILogger logger);

    [LoggerMessage(EventId = 2101, Level = LogLevel.Warning, Message = "Looking for security events failed ({Exception}); trying again shortly")]
    private static partial void LogScanFailed(ILogger logger, string exception);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Warning, Message = "Couldn't save where the security alerts got to ({Exception}); after a restart some events may alert again")]
    private static partial void LogStateNotSaved(ILogger logger, string exception);
}
