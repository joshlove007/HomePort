using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Hosting;
using HomePort.Web.Settings;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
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

    /// <summary>The sections whose TLS options are watched, with how they're named in alerts and their defaults.</summary>
    private static readonly (string Section, string Label, Func<object> Defaults)[] TlsSections =
    [
        (LdapSettings.Section, "Directory (LDAP)", () => new LdapSettings()),
        (JellyfinSsoSettings.Section, "Jellyfin sign-on", () => new JellyfinSsoSettings()),
        (SeerrSsoSettings.Section, "Seerr sign-on", () => new SeerrSsoSettings()),
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FailedSignInCounter _failures = new();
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
                catch (Exception exception) when (exception is not OperationCanceledException && exception is not OutOfMemoryException)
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
            var settings = await SecurityAlertSettings.LoadAsync(store, scope.ServiceProvider.GetRequiredService<SecretStore>(), cancellationToken);
            if (_state is null && await StartAsync(db, store, now, cancellationToken))
            {
                return [];
            }

            var state = _state!;
            var raised = new List<SecurityAlert>();
            void Raise(SecurityAlert alert)
            {
                if (!settings.IsOn(alert.Event))
                {
                    return;
                }

                var passed = throttle.TryPass(alert, out var extra);
                raised.AddRange(extra);
                if (passed)
                {
                    raised.Add(alert);
                }
            }

            var scan = new ScanContext(db, settings, _failures, Raise, state);
            var cursor = state.AuditCursor;
            try
            {
                var entries = await db.AuditLog.AsNoTracking()
                    .Where(a => a.Id > cursor)
                    .OrderBy(a => a.Id)
                    .Take(BatchSize)
                    .ToListAsync(cancellationToken);
                foreach (var entry in entries)
                {
                    if (now - entry.Time < CatchUpLimit)
                    {
                        await AuditAlerts.ClassifyAsync(scan, entry, cancellationToken);
                    }

                    cursor = entry.Id;
                }

                scan.StateChanged |= await CheckAdminsAsync(db, state, entries, now, Raise, cancellationToken);
                scan.StateChanged |= await CheckGateAsync(store, state, entries, now, Raise, logger, cancellationToken);
                scan.StateChanged |= await CheckTlsAsync(db, state, now, Raise, cancellationToken);
                // Only once caught up: while working through a backlog, failures are counted by their own times, and the
                // wall clock would drop the ones the next batch still needs.
                if (entries.Count < BatchSize)
                {
                    _failures.Prune(now, TimeSpan.FromMinutes(Math.Clamp(settings.FailedSignInMinutes, 1, 24 * 60)));
                }
            }
            finally
            {
                // Whatever this look got to: alerts already through the throttle must go out, or they'd be lost.
                AuditAlerts.RaiseFailures(scan.FailureAlerts, now, Raise);
                // A summary is for an event that's still switched on.
                raised.AddRange(throttle.Due(now).Where(alert => settings.IsOn(alert.Event)));
                raised = [.. raised.OrderByDescending(SecurityAlertSender.IsUrgent)];
                if (settings.AnyChannel)
                {
                    foreach (var alert in raised)
                    {
                        sender.TryQueue(alert);
                    }
                }

                var cursorMoved = cursor != state.AuditCursor;
                state.AuditCursor = cursor;
                // Also when deliveries finished (or were queued) since the last save, so the checkpoint never lists an
                // alert that was already sent.
                if (scan.StateChanged || raised.Count > 0 || sender.PendingVersion != _pendingSaved ||
                    (cursorMoved && now - _stateWritten >= CursorWriteInterval))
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
    private async Task<bool> StartAsync(HomePortDb db, SettingsStore store, DateTime now, CancellationToken cancellationToken)
    {
        var tls = await ReadTlsAsync(db, cancellationToken);
        var last = await db.AuditLog.MaxAsync(a => (long?)a.Id, cancellationToken) ?? 0;
        var gateOn = await GateOnAsync(store, logger, cancellationToken);
        if (SecurityAlertState.Load(StatePath) is { } saved)
        {
            // A database restored from an older backup: start from its end rather than wait for ids to catch up.
            saved.AuditCursor = Math.Min(saved.AuditCursor, last);
            saved.GateOn ??= gateOn;
            // What was last seen stays the baseline, so a weakening saved while HomePort was stopped still alerts.
            foreach (var (section, json) in tls)
            {
                saved.Tls.TryAdd(section, json);
            }

            _state = saved;
            _stateWritten = now;
            sender.Restore(saved.Pending, saved.HeldBack);
            SaveState(now);
            return false;
        }

        _state = new SecurityAlertState
        {
            AuditCursor = last,
            Admins = await CurrentAdminsAsync(db, cancellationToken),
            GateOn = gateOn,
            Tls = tls.ToDictionary(t => t.Section, t => t.Json, StringComparer.Ordinal),
        };
        SaveState(now);
        return true;
    }

    /// <summary>
    /// The fallback for the built-in gate going from on to off without a <c>gate.proxy</c> entry saying so (the config
    /// API, an import): the stored setting against the state the entries left. Returns whether that state changed.
    /// </summary>
    private static async Task<bool> CheckGateAsync(
        SettingsStore store, SecurityAlertState state, List<AuditEntry> entries, DateTime now, Action<SecurityAlert> raise, ILogger logger,
        CancellationToken cancellationToken)
    {
        var on = await GateOnAsync(store, logger, cancellationToken);
        if (state.GateOn == on)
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
            _state.Save(StatePath);
            _stateWritten = now;
            _pendingSaved = version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStateNotSaved(logger, exception.GetType().Name);
        }
    }

    private static Task<Dictionary<int, int>> CurrentAdminsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().Where(u => u.GroupId <= GroupLevels.CoAdmin).ToDictionaryAsync(u => u.Id, u => u.GroupId, cancellationToken);

    /// <summary>
    /// The fallback for accounts that are Admins or Co-Admins now and weren't (or were only Co-Admins) after this look's
    /// entries, however they got there without an entry saying so: a group mapping at sign-in or an import. Returns
    /// whether the set changed.
    /// </summary>
    private static async Task<bool> CheckAdminsAsync(
        HomePortDb db, SecurityAlertState state, List<AuditEntry> entries, DateTime now, Action<SecurityAlert> raise, CancellationToken cancellationToken)
    {
        var current = await db.Users.AsNoTracking()
            .Where(u => u.GroupId <= GroupLevels.CoAdmin)
            .Select(u => new { u.Id, u.Username, u.GroupId })
            .ToListAsync(cancellationToken);
        foreach (var user in current.Where(u => !state.Admins.TryGetValue(u.Id, out var before) || before > u.GroupId))
        {
            raise(AuditAlerts.NewAdmin(user.Id, user.Username, user.GroupId, ChangedBy(entries, user.Id), now));
        }

        var changed = current.Count != state.Admins.Count || current.Any(u => !state.Admins.TryGetValue(u.Id, out var group) || group != u.GroupId);
        if (changed)
        {
            state.Admins = current.ToDictionary(u => u.Id, u => u.GroupId);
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

    /// <summary>Compares each watched section with the one last seen (kept in the checkpoint). Returns whether any changed.</summary>
    private static async Task<bool> CheckTlsAsync(HomePortDb db, SecurityAlertState state, DateTime now, Action<SecurityAlert> raise, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var (section, json) in await ReadTlsAsync(db, cancellationToken))
        {
            if (state.Tls.TryGetValue(section, out var before) && before == json)
            {
                continue;
            }

            if (before is not null && JsonNode.Parse(before) is JsonObject old && JsonNode.Parse(json) is JsonObject next &&
                CredentialBindings.WeakensTls(section, old, next))
            {
                raise(AuditAlerts.TlsWeakened(Array.Find(TlsSections, s => s.Section == section).Label, now, section));
            }

            state.Tls[section] = json;
            changed = true;
        }

        return changed;
    }

    /// <summary>Each watched section as stored, or as its defaults when it was never saved.</summary>
    private static async Task<List<(string Section, string Json)>> ReadTlsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var names = TlsSections.Select(s => s.Section).ToList();
        var stored = await db.Settings.AsNoTracking().Where(s => names.Contains(s.Name)).ToDictionaryAsync(s => s.Name, s => s.Json, cancellationToken);
        return [.. TlsSections.Select(s => (s.Section, stored.TryGetValue(s.Section, out var json) ? json : DefaultsJson(s.Defaults())))];
    }

    private static string DefaultsJson(object defaults) => JsonSerializer.Serialize(defaults, defaults.GetType(), StoredJson);

    // The gate section as the gate itself reads it: one that doesn't fit its class is off (GateConfig does the same),
    // logged rather than stopping every look.
    private static async Task<bool> GateOnAsync(SettingsStore store, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return (await store.GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).ProxyEnabled;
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
