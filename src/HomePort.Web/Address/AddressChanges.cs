using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;

namespace HomePort.Web.Address;

/// <summary>A change to the address settings: the values to set, and the settings to give back to Compose.</summary>
/// <param name="KeepOldHost">When the public address moves, HomePort's old name becomes an additional one.</param>
internal sealed record AddressEdit(AddressValues Set, IReadOnlySet<string> UseCompose, bool KeepOldHost, bool AcceptWarnings);

/// <summary>
/// Changes the address settings of the running HomePort. A change is live at once and undoes itself after
/// <see cref="AddressSettings.ConfirmWithin"/> unless an Admin confirms it from the address that will be used. Every step
/// is one write to the settings row, whose transaction decides between a confirmation and an undo; this service brings
/// the running values in line with the row, and sees a change the <c>admin</c> command made within
/// <see cref="ReadEvery"/>.
/// </summary>
internal sealed partial class AddressChanges(IServiceScopeFactory scopes, HomePortOptions options, GateConfig gate, TimeProvider time, ILogger<AddressChanges> logger)
    : BackgroundService
{
    public const string UpdateAction = "address.update";
    public const string ConfirmAction = "address.confirm";
    public const string UndoAction = "address.undo";
    public const string ResetAction = "address.reset";

    /// <summary>Seconds between looks at the row when nothing is waiting.</summary>
    public const int ReadEvery = 5;

    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private string? _appliedJson;
    private bool _loaded;
    // The change waiting now, and when this process first saw it: the time also runs out if the clock is set back.
    private volatile Waiting? _pending;
    // Undone in memory, whether or not the database could be told yet.
    private volatile string? _undone;

    private sealed record Waiting(PendingAddress Change, long Seen);

    /// <summary>The values in use changed, or a change was confirmed or undone.</summary>
    public event Action? Changed;

    /// <summary>
    /// Stages the change in the caller's transaction (<see cref="AdminWrite"/>); call <see cref="RefreshAsync"/> once it's
    /// committed. On a page the person confirms it's them; the API takes only a token with <c>admin:high</c>.
    /// </summary>
    public async Task<(AdminError? Error, AddressCheck? Check)> SaveAsync(
        AdminCall call, AddressEdit edit, string? requestHost, string? code, CancellationToken cancellationToken)
    {
        if (Refused(call) is { } refused)
        {
            return (refused, null);
        }

        if (!call.IsToken && call.Via.Kind != AdminVia.Ui)
        {
            return (new AdminError(StatusCodes.Status403Forbidden, "Change this on Admin > Address and network, where you confirm it's you.", Code: "address.page-only"), null);
        }

        var (settings, _, _) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        if (settings.Pending is not null)
        {
            return (new AdminError(StatusCodes.Status409Conflict, "Another change is waiting to be confirmed. Confirm or undo it first.", Code: "address.pending"), null);
        }

        var now = options.Address;
        var next = Merge(settings.Saved, edit);
        requestHost = requestHost is null ? null : GateSettings.NormalizeHostName(requestHost);
        var clientAddress = call.Caller.SessionId is { } sessionId ? (await call.Db.Sessions.FindAsync([sessionId], cancellationToken))?.IpAddress : null;
        var check = await AddressRules.CheckAsync(call.Services, options, next, requestHost, clientAddress, cancellationToken);
        if (check.Errors.Count > 0)
        {
            return (new AdminError(StatusCodes.Status422UnprocessableEntity, string.Join(" ", check.Errors.Values), Code: "validation"), check);
        }

        if (check.Warnings.Count > 0 && !edit.AcceptWarnings)
        {
            return (new AdminError(StatusCodes.Status422UnprocessableEntity, string.Join(" ", check.Warnings), Code: "address.warnings"), check);
        }

        var old = now.PortalHost;
        var movedTo = AddressSnapshot.From(options.Compose, new AddressSettings { Saved = next }).Snapshot;
        if (edit.KeepOldHost && old is not null && movedTo.PortalHost != old && !UnknownHosts.IsLoopback(old) && UnknownHosts.OwnName(old) is { } keep &&
            !movedTo.AdditionalHosts.Contains(keep))
        {
            next.AdditionalHosts = [.. movedTo.AdditionalHosts, keep];
            movedTo = AddressSnapshot.From(options.Compose, new AddressSettings { Saved = next }).Snapshot;
        }

        var changes = Differences(now, movedTo);
        if (changes.Count == 0 && Same(settings.Saved, next))
        {
            return (null, check);
        }

        // Last, since a code works once.
        if (!call.IsToken && await FreshCode.RequireAsync(call, code, "address-code", cancellationToken) is { } notThem)
        {
            return (notThem, check);
        }

        // Values that stay the same (only taken over from Compose, or given back) need nobody to try them.
        if (changes.Count > 0)
        {
            settings.Pending = new PendingAddress
            {
                Id = Guid.NewGuid().ToString("N"),
                Until = call.Now + AddressSettings.ConfirmWithin,
                By = call.Caller.Username,
                Previous = settings.Saved,
                OldHosts = [.. new[] { old, old is null ? requestHost : null }.Concat(now.AdditionalHosts.Select(UnknownHosts.OwnName)).OfType<string>().Distinct()],
                ChecksConnection = movedTo.PublicUrl != now.PublicUrl || !movedTo.TrustedProxyNetworks.SequenceEqual(now.TrustedProxyNetworks),
            };
            // Sign-ins while it waits use the new domain, so both may need cleaning up, whichever stays.
            if (!AddressSnapshot.SameDomain(now.CookieDomain, movedTo.CookieDomain))
            {
                settings.FormerCookieDomains = [.. new[] { movedTo.CookieDomain, now.CookieDomain }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!.Trim())
                    .Concat(settings.FormerCookieDomains).Distinct(StringComparer.OrdinalIgnoreCase).Take(AddressSettings.MaxFormerCookieDomains)];
            }
        }

        settings.Saved = next;
        AdminAudit.Add(call, UpdateAction, changes.Count == 0
            ? "Where the values come from changed; the values stay the same"
            : $"{string.Join("; ", changes)}; undone in 2 minutes unless confirmed");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return (null, check);
    }

    /// <summary>What <see cref="SaveAsync"/> would say about the values, without saving anything.</summary>
    public async Task<AddressCheck> CheckAsync(IServiceProvider services, AddressEdit edit, string? requestHost, string? clientAddress, CancellationToken cancellationToken)
    {
        var (settings, _, _) = await AddressSettings.ReadAsync(services.GetRequiredService<HomePortDb>(), cancellationToken);
        return await AddressRules.CheckAsync(services, options, Merge(settings.Saved, edit), requestHost, clientAddress, cancellationToken);
    }

    /// <summary>Keeps the waiting change <paramref name="id"/>, in the caller's transaction. A person decides this, never a token.</summary>
    public async Task<AdminError?> ConfirmAsync(AdminCall call, string? id, CancellationToken cancellationToken)
    {
        if (Refused(call) is { } refused)
        {
            return refused;
        }

        var (settings, _, _) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        if (call.IsToken || settings.Pending is not { } pending || pending.Id != id || pending.Id == _undone || Expired(pending))
        {
            return new AdminError(StatusCodes.Status409Conflict, "That change was already undone.", Code: "address.expired");
        }

        settings.Pending = null;
        AdminAudit.Add(call, ConfirmAction, "The new address settings are kept");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return null;
    }

    /// <summary>Undoes the waiting change <paramref name="id"/> at once, in the caller's transaction.</summary>
    public static async Task<AdminError?> UndoAsync(AdminCall call, string? id, CancellationToken cancellationToken)
    {
        if (Refused(call) is { } refused)
        {
            return refused;
        }

        var (settings, _, _) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        if (settings.Pending is not { } pending || pending.Id != id)
        {
            return new AdminError(StatusCodes.Status409Conflict, "That change isn't waiting any more.", Code: "address.expired");
        }

        settings.Undo();
        AdminAudit.Add(call, UndoAction, "The address settings are back to what they were");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return null;
    }

    /// <summary>For the <c>admin</c> command: every setting back to its Compose value, whatever is waiting. False when all were.</summary>
    public static async Task<bool> ResetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var (settings, json, readable) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        if (json is null || (readable && settings.Pending is null && settings.Saved.IsEmpty))
        {
            return false;
        }

        // Former cookie domains stay: browsers still hold cookies there.
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(
            AddressSettings.Section, new AddressSettings { FormerCookieDomains = settings.FormerCookieDomains }, cancellationToken);
        AdminAudit.Add(call, ResetAction, "Address and network settings back to the Compose values");
        await call.Db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Brings the values in use in line with the saved row.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshing.WaitAsync(cancellationToken);
        try
        {
            AddressSettings settings;
            string? json;
            bool readable;
            await using (var scope = scopes.CreateAsyncScope())
            {
                (settings, json, readable) = await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), cancellationToken);
            }

            if (_loaded && json == _appliedJson)
            {
                return;
            }

            if (!readable)
            {
                LogUnreadable(logger);
            }

            if (settings.Pending is { } pending)
            {
                if (pending.Id == _undone || Expired(pending))
                {
                    // Not brought back while the database still has it; TickAsync writes the undo.
                    _undone = pending.Id;
                    _pending = new Waiting(pending, time.GetTimestamp());
                    settings.Undo();
                }
                else if (_pending?.Change.Id != pending.Id)
                {
                    _pending = new Waiting(pending, time.GetTimestamp());
                }
            }
            else
            {
                _pending = null;
            }

            await ApplyAsync(settings);
            (_appliedJson, _loaded) = (json, true);
        }
        finally
        {
            _refreshing.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>Once a second: undoes a change whose time ran out.</summary>
    internal async Task TickAsync(bool read, CancellationToken cancellationToken)
    {
        if (_pending is { } waiting && (waiting.Change.Id == _undone || Expired(waiting.Change)))
        {
            await UndoExpiredAsync(waiting.Change, cancellationToken);
        }
        else if (read || _pending is not null)
        {
            await RefreshAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        var ticks = 0;
        try
        {
            do
            {
                try
                {
                    await TickAsync(read: ticks++ % ReadEvery == 0, stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Tried again at the next tick; the undo itself has already happened in memory.
                    LogFailed(logger, exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override void Dispose()
    {
        _refreshing.Dispose();
        base.Dispose();
    }

    // Memory first, so a database that can't be written never keeps a bad value in use.
    private async Task UndoExpiredAsync(PendingAddress pending, CancellationToken cancellationToken)
    {
        if (_undone != pending.Id)
        {
            _undone = pending.Id;
            await _refreshing.WaitAsync(cancellationToken);
            try
            {
                await ApplyAsync(new AddressSettings { Saved = pending.Previous, FormerCookieDomains = [.. options.Address.FormerCookieDomains] });
                _appliedJson = null;
                _loaded = false;
            }
            finally
            {
                _refreshing.Release();
            }

            LogUndone(logger);
            Changed?.Invoke();
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await AdminWrite.RunAsync(db, async () =>
            {
                var (settings, _, _) = await AddressSettings.ReadAsync(db, cancellationToken);
                if (settings.Pending?.Id == pending.Id)
                {
                    settings.Undo();
                    db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, Action = UndoAction, Detail = "Nobody confirmed the new address settings in time, so they were undone" });
                    await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
                }

                return null;
            }, cancellationToken);
        }

        // Also puts a confirmation back that won the race for the row.
        _pending = null;
        await RefreshAsync(cancellationToken);
    }

    private bool Expired(PendingAddress pending) =>
        time.GetUtcNow().UtcDateTime >= pending.Until ||
        (_pending is { } seen && seen.Change.Id == pending.Id && time.GetElapsedTime(seen.Seen) >= AddressSettings.ConfirmWithin);

    private async Task ApplyAsync(AddressSettings settings)
    {
        var (snapshot, unusable) = AddressSnapshot.From(options.Compose, settings);
        foreach (var field in unusable)
        {
            LogUnusable(logger, field);
        }

        var before = options.Address;
        options.Apply(snapshot);
        // The gate's routes carry the public address, the frame sites and the cookie domain.
        if (Differences(before, snapshot).Count > 0)
        {
            try
            {
                await gate.ReloadAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogGate(logger, exception);
            }
        }
    }

    private static AdminError? Refused(AdminCall call) =>
        call.Caller.GroupId != GroupLevels.Admin ? new AdminError(StatusCodes.Status403Forbidden, "Only Admins change HomePort's address and network settings.")
        : call.MayChange(ItemOwner.HomePort) ?? (call.IsToken ? call.HighRisk("address and network settings", "This needs a token with admin:high.") : null);

    private static AddressValues Merge(AddressValues saved, AddressEdit edit)
    {
        bool Compose(string field) => edit.UseCompose.Contains(field);
        return new AddressValues
        {
            PublicUrl = Compose(AddressRules.PublicUrlField) ? null : edit.Set.PublicUrl ?? saved.PublicUrl,
            TrustedProxyNetworks = Compose(AddressRules.NetworksField) ? null : edit.Set.TrustedProxyNetworks ?? saved.TrustedProxyNetworks,
            FrameAncestors = Compose(AddressRules.FrameSitesField) ? null : edit.Set.FrameAncestors ?? saved.FrameAncestors,
            CookieDomain = Compose(AddressRules.CookieDomainField) ? null : edit.Set.CookieDomain ?? saved.CookieDomain,
            AdditionalHosts = Compose(AddressRules.HostsField) ? null : edit.Set.AdditionalHosts ?? saved.AdditionalHosts,
        };
    }

    private static bool Same(AddressValues a, AddressValues b) =>
        a.PublicUrl == b.PublicUrl && a.CookieDomain == b.CookieDomain && Same(a.TrustedProxyNetworks, b.TrustedProxyNetworks) &&
        Same(a.FrameAncestors, b.FrameAncestors) && Same(a.AdditionalHosts, b.AdditionalHosts);

    private static bool Same(List<string>? a, List<string>? b) => a is null || b is null ? a is null && b is null : a.SequenceEqual(b);

    /// <summary>The settings whose value differs, in words ("public address https://a to https://b").</summary>
    internal static List<string> Differences(AddressSnapshot before, AddressSnapshot after)
    {
        var changes = new List<string>();
        Compare("public address", before.PublicUrl, after.PublicUrl);
        Compare("trusted proxies", string.Join(", ", before.TrustedProxyNetworks), string.Join(", ", after.TrustedProxyNetworks));
        Compare("sites that may show HomePort", string.Join(", ", before.FrameAncestors), string.Join(", ", after.FrameAncestors));
        Compare("cookie domain", before.CookieDomain, after.CookieDomain);
        Compare("additional names", string.Join(", ", before.AdditionalHosts), string.Join(", ", after.AdditionalHosts));
        return changes;

        void Compare(string what, string? from, string? to)
        {
            if ((from ?? string.Empty) != (to ?? string.Empty))
            {
                changes.Add($"{what}: {Words(from)} -> {Words(to)}");
            }
        }

        static string Words(string? value) => string.IsNullOrEmpty(value) ? "none" : value;
    }

    [LoggerMessage(EventId = 210, Level = LogLevel.Warning, Message = "The saved address settings can't be read, so the Compose values are used. Save them again on Admin > Address and network.")]
    private static partial void LogUnreadable(ILogger logger);

    [LoggerMessage(EventId = 211, Level = LogLevel.Warning, Message = "The saved {Setting} can't be used, so its Compose value is. Save it again on Admin > Address and network.")]
    private static partial void LogUnusable(ILogger logger, string setting);

    [LoggerMessage(EventId = 212, Level = LogLevel.Warning, Message = "Nobody confirmed the new address settings in time, so they were undone.")]
    private static partial void LogUndone(ILogger logger);

    [LoggerMessage(EventId = 213, Level = LogLevel.Error, Message = "The address settings couldn't be read or saved; trying again.")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 214, Level = LogLevel.Error, Message = "The gate couldn't take over the new address settings.")]
    private static partial void LogGate(ILogger logger, Exception exception);
}
