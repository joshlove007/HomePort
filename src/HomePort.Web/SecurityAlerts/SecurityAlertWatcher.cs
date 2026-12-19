using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Settings;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>Where the watcher got to, kept in the <c>securityAlerts.state</c> section so a restart neither repeats nor skips events.</summary>
internal sealed class SecurityAlertState
{
    public const string Section = "securityAlerts.state";

    public long AuditCursor { get; set; }

    /// <summary>Accounts in the Admin or Co-Admin group at the last scan, with their group.</summary>
    public Dictionary<int, int> Admins { get; set; } = [];
}

/// <summary>
/// Reads what happened since its last look and raises alerts for it, every few seconds in the background: new audit
/// entries (<see cref="AuditAlerts"/>), accounts that joined the Admin or Co-Admin group by any path, and directory or
/// app sign-on settings saved with weaker TLS. Nothing on the request path waits for it. Alerts pass the
/// <see cref="SecurityAlertThrottle"/> and go to the <see cref="SecurityAlertSender"/>'s queue.
/// </summary>
internal sealed partial class SecurityAlertWatcher(
    IServiceScopeFactory scopes, TimeProvider time, SecurityAlertThrottle throttle, SecurityAlertSender sender, ILogger<SecurityAlertWatcher> logger) : BackgroundService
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
    private readonly Dictionary<string, string> _tls = new(StringComparer.Ordinal);
    private SecurityAlertState? _state;
    private DateTime _stateWritten;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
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

    /// <summary>
    /// One look: returns the alerts it raised (after the throttle), which are queued when a channel is on. The first
    /// look after a fresh install only notes where things stand.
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
            if (_state is null && await StartAsync(db, store, now, cancellationToken))
            {
                return [];
            }

            var state = _state!;
            var settings = await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken);
            var raised = new List<SecurityAlert>();
            void Raise(SecurityAlert alert)
            {
                if (!settings.IsOn(alert.Event))
                {
                    return;
                }

                if (throttle.TryPass(alert, out var summary))
                {
                    if (summary is not null)
                    {
                        raised.Add(summary);
                    }

                    raised.Add(alert);
                }
            }

            var scan = new ScanContext(db, settings, _failures, Raise);
            var entries = await db.AuditLog.AsNoTracking()
                .Where(a => a.Id > state.AuditCursor)
                .OrderBy(a => a.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            var cursorMoved = entries.Count > 0;
            foreach (var entry in entries)
            {
                if (now - entry.Time < CatchUpLimit)
                {
                    await AuditAlerts.ClassifyAsync(scan, entry, cancellationToken);
                }

                state.AuditCursor = entry.Id;
            }

            var adminsChanged = await CheckAdminsAsync(db, state, entries, now, Raise, cancellationToken);
            await CheckTlsAsync(db, now, Raise, cancellationToken);
            _failures.Prune(now, TimeSpan.FromMinutes(Math.Clamp(settings.FailedSignInMinutes, 1, 24 * 60)));
            raised.AddRange(throttle.Due(now));

            if (adminsChanged || raised.Count > 0 || (cursorMoved && now - _stateWritten >= CursorWriteInterval))
            {
                await store.SaveAsync(SecurityAlertState.Section, state, cancellationToken);
                _stateWritten = now;
            }

            if (settings.AnyChannel)
            {
                foreach (var alert in raised)
                {
                    sender.TryQueue(alert);
                }
            }

            return raised;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads where the last run got to. True on a fresh install: everything until now is the starting point.</summary>
    private async Task<bool> StartAsync(HomePortDb db, SettingsStore store, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var (section, json) in await ReadTlsAsync(db, cancellationToken))
        {
            _tls[section] = json;
        }

        if (await db.Settings.AsNoTracking().AnyAsync(s => s.Name == SecurityAlertState.Section, cancellationToken))
        {
            _state = await store.GetAsync<SecurityAlertState>(SecurityAlertState.Section, cancellationToken);
            _stateWritten = now;
            return false;
        }

        _state = new SecurityAlertState
        {
            AuditCursor = await db.AuditLog.MaxAsync(a => (long?)a.Id, cancellationToken) ?? 0,
            Admins = await CurrentAdminsAsync(db, cancellationToken),
        };
        await store.SaveAsync(SecurityAlertState.Section, _state, cancellationToken);
        _stateWritten = now;
        return true;
    }

    private static Task<Dictionary<int, int>> CurrentAdminsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().Where(u => u.GroupId <= GroupLevels.CoAdmin).ToDictionaryAsync(u => u.Id, u => u.GroupId, cancellationToken);

    /// <summary>
    /// Accounts that are Admins or Co-Admins now and weren't (or were only Co-Admins) at the last look, however they
    /// got there: the users page, the API, the command line, a group mapping at sign-in or an import. Returns whether
    /// the set changed.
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
            var role = user.GroupId == GroupLevels.Admin ? "an Admin" : "a Co-Admin";
            var name = AuditAlerts.Name(user.Username);
            var by = ChangedBy(entries, user.Id) is { } actor ? $" {actor} made the change." : string.Empty;
            raise(new SecurityAlert(SecurityEvent.NewAdmin, $"{name} is now {role}",
                $"The account {name} is now {role}.{by} If you didn't expect this, check the Users page and the audit log.",
                now, $"new-admin:{user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)}", user.Username));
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

    private async Task CheckTlsAsync(HomePortDb db, DateTime now, Action<SecurityAlert> raise, CancellationToken cancellationToken)
    {
        foreach (var (section, json) in await ReadTlsAsync(db, cancellationToken))
        {
            if (_tls.TryGetValue(section, out var before) && before == json)
            {
                continue;
            }

            if (before is not null && JsonNode.Parse(before) is JsonObject old && JsonNode.Parse(json) is JsonObject next &&
                CredentialBindings.WeakensTls(section, old, next))
            {
                raise(AuditAlerts.TlsWeakened(Array.Find(TlsSections, s => s.Section == section).Label, now, section));
            }

            _tls[section] = json;
        }
    }

    /// <summary>Each watched section as stored, or as its defaults when it was never saved.</summary>
    private static async Task<List<(string Section, string Json)>> ReadTlsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var names = TlsSections.Select(s => s.Section).ToList();
        var stored = await db.Settings.AsNoTracking().Where(s => names.Contains(s.Name)).ToDictionaryAsync(s => s.Name, s => s.Json, cancellationToken);
        return [.. TlsSections.Select(s => (s.Section, stored.TryGetValue(s.Section, out var json) ? json : DefaultsJson(s.Defaults())))];
    }

    private static string DefaultsJson(object defaults) => JsonSerializer.Serialize(defaults, defaults.GetType(), StoredJson);

    [LoggerMessage(EventId = 2101, Level = LogLevel.Warning, Message = "Looking for security events failed ({Exception}); trying again shortly")]
    private static partial void LogScanFailed(ILogger logger, string exception);
}
