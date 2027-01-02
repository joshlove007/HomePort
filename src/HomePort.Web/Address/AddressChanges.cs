using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Address;

/// <summary>A change to the address settings: the values to set, and the settings to give back to Compose.</summary>
/// <param name="KeepOldHost">When the public address moves, HomePort's old name becomes an additional one.</param>
/// <param name="Replaces">The token's waiting change that the page said this one takes the place of (<see cref="PendingAddress.TokenId"/>).</param>
internal sealed record AddressEdit(AddressValues Set, IReadOnlySet<string> UseCompose, bool KeepOldHost, bool AcceptWarnings, string? Replaces = null);

/// <summary>
/// Changes the address settings of the running HomePort. A change is live at once and undoes itself after
/// <see cref="AddressSettings.ConfirmWithin"/> unless an Admin confirms it from the address that will be used; the first
/// page asked for there makes that <see cref="AddressSettings.ConfirmWithinOnceReached"/>, once. Every step
/// is one write to the settings row, whose transaction decides between a confirmation and an undo; this service brings
/// the running values in line with the row, and sees a change the <c>admin</c> command made within
/// <see cref="ReadEvery"/>.
/// </summary>
internal sealed partial class AddressChanges(
    IServiceScopeFactory scopes, HomePortOptions options, GateConfig gate, IEnumerable<ITriedSetting> tried, TimeProvider time, ILogger<AddressChanges> logger)
    : BackgroundService
{
    public const string UpdateAction = "address.update";
    public const string ConfirmAction = "address.confirm";
    public const string UndoAction = "address.undo";
    public const string ResetAction = "address.reset";

    /// <summary>Seconds between looks at the row when nothing is waiting.</summary>
    public const int ReadEvery = 5;

    // How long an undo waits for the database before it goes by what was read last.
    private static readonly TimeSpan LookFor = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private string? _appliedJson;
    private bool _loaded;
    // The change waiting now, and when this process first saw it: the time also runs out if the clock is set back.
    private volatile WaitingChange? _pending;
    // Undone in memory, whether or not the database could be told yet.
    private volatile string? _undone;
    // The change whose extension is given or being given.
    private string? _extending;
    // The gate still runs on other values: its last reload failed.
    private bool _gateOwed;
    // Sections of a change that ended without being kept or undone, a damaged row that the admin command reset for example, and
    // what the change wrote. They're back in use, and TickAsync writes that down.
    private volatile List<(SectionBefore Before, string? Wrote)> _left = [];
    // What each ITriedSetting has taken over.
    private readonly Dictionary<string, string?> _sections = new(StringComparer.Ordinal);

    private sealed record WaitingChange(PendingAddress Change, long Seen, KnownTrial Known);

    private void Wait(WaitingChange? change) => (_pending, options.KnownTrial) = (change, change?.Known);

    // When this process first saw that a token's change ended without being kept, for the same reason.
    private volatile EndedTrial? _tokenTrial;

    private sealed record EndedTrial(DateTime Ended, long Seen);

    /// <summary>
    /// The saved settings, for everything that asks for them: what they are, and whether they could be read. While a change waits
    /// and they can't be read any more, they are what HomePort last read, so the change is still undone.
    /// </summary>
    public Task<AddressRow> ReadAsync(HomePortDb db, CancellationToken cancellationToken) => AddressSettings.ReadAsync(db, cancellationToken, options.KnownTrial);

    /// <summary>The values in use changed, or a change was confirmed or undone.</summary>
    public event Action? Changed;

    /// <summary>
    /// Stages the change in the caller's transaction (<see cref="AdminWrite"/>); call <see cref="RefreshAsync"/> once it's
    /// committed. On a page the person confirms it's them, and a change that a token is trying gives way to theirs. The API
    /// takes only a token with <c>address:write</c> and <c>admin:high</c>. In a plan, the approval confirms it and accepts the
    /// warnings.
    /// </summary>
    public async Task<(AdminError? Error, AddressCheck? Check)> SaveAsync(
        AdminCall call, AddressEdit edit, string? requestHost, string? code, CancellationToken cancellationToken)
    {
        await SettleAsync(call.Services, call.Now, cancellationToken);
        var settings = (await ReadAsync(call.Db, cancellationToken)).Settings;
        if (CannotStart(call, settings, edit.Replaces) is { } refused)
        {
            return (refused, null);
        }

        // All from this transaction: the values HomePort runs on can be a few seconds behind the row.
        var replaced = settings.Pending;
        var before = Saved(settings);
        if (replaced is not null)
        {
            await settings.UndoAsync(call.Db, call.Now, cancellationToken);
        }

        var now = Settled(settings);
        var next = Merge(settings.Saved, edit);
        requestHost = requestHost is null ? null : GateSettings.NormalizeHostName(requestHost);
        var clientAddress = call.Caller.SessionId is { } sessionId ? (await call.Db.Sessions.FindAsync([sessionId], cancellationToken))?.IpAddress : null;
        var check = await AddressRules.CheckAsync(call.Services, options, next, requestHost, clientAddress, now, cancellationToken,
            byToken: call.IsToken || IsPlanned(call));
        if (check.Errors.Count > 0)
        {
            return (new AdminError(StatusCodes.Status422UnprocessableEntity, string.Join(" ", check.Errors.Values), Code: "validation"), check);
        }

        if (check.CookieDomainUnchecked && call.IsToken && !IsPlanned(call))
        {
            // In a plan it's checked against the name the approver has HomePort open at.
            check.Warnings.Add("HomePort has no public address, so it can't check here that the cookie domain covers its own name.");
        }

        if (check.Warnings.Count > 0 && !edit.AcceptWarnings && !IsPlanned(call))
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
        if (changes.Count == 0 && replaced is null && Same(settings.Saved, next))
        {
            return (null, check);
        }

        var alone = call.IsToken && !IsPlanned(call);
        if (alone && settings.TokenTrialEnded is { } ended && PauseLeft(ended, call.Now) is { Ticks: > 0 } wait)
        {
            return (new AdminError(StatusCodes.Status429TooManyRequests,
                "Nobody kept the last change a token tried, so tokens wait 10 minutes before the next one. An Admin can make the change on Address and network now.",
                Code: "address.token-pause") { RetryAfter = wait }, check);
        }

        // Last, since a code works once.
        if (await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken, code, ConfirmNeed.SecondStep) is { } notThem)
        {
            return (notThem, check);
        }

        // Values that stay the same (only taken over from Compose, or given back) need nobody to try them, but what a token
        // does, by itself or by a plan, is always for an Admin to keep.
        if (changes.Count > 0 || call.IsToken || IsPlanned(call))
        {
            settings.Pending = Waiting(call, settings, requestHost,
                checksConnection: movedTo.PublicUrl != now.PublicUrl || !movedTo.TrustedProxyNetworks.SequenceEqual(now.TrustedProxyNetworks),
                now, replaced is null ? null : before.PortalHost);
            // Sign-ins while it waits use the new domain, so both may need cleaning up, whichever stays.
            if (!AddressSnapshot.SameDomain(now.CookieDomain, movedTo.CookieDomain))
            {
                settings.FormerCookieDomains = [.. new[] { movedTo.CookieDomain, now.CookieDomain }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!.Trim())
                    .Concat(settings.FormerCookieDomains).Distinct(StringComparer.OrdinalIgnoreCase).Take(AddressSettings.MaxFormerCookieDomains)];
            }
        }

        settings.Saved = next;
        if (replaced is not null)
        {
            AdminAudit.Add(call, UndoAction, $"The change that API token '{replaced.TokenName}' was trying gave way to an Admin's");
        }

        AdminAudit.Add(call, UpdateAction, (changes.Count == 0 ? "Where the values come from changed; the values stay the same" : string.Join("; ", changes)) +
            (settings.Pending is null ? string.Empty : "; undone in 2 minutes unless confirmed"));
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return (null, check);
    }

    /// <summary>
    /// For another feature's setting (<see cref="ITriedSetting"/>): saves <paramref name="value"/> as its section, in the
    /// caller's transaction, to be undone like an address change unless an Admin confirms it on Address and network. The
    /// feature validates first; call <see cref="RefreshAsync"/> once it's committed. One change waits at a time.
    /// </summary>
    /// <param name="action">The audit action, with <paramref name="detail"/> saying what changes.</param>
    /// <param name="checksConnection">The confirming request must arrive as it should (https, a trusted proxy).</param>
    public async Task<AdminError?> TryAsync<T>(
        AdminCall call, string section, T value, string action, string detail, string? requestHost, string? code, bool checksConnection, CancellationToken cancellationToken)
        where T : class
    {
        if (!tried.Any(setting => setting.Section == section))
        {
            throw new ArgumentException($"No {nameof(ITriedSetting)} is registered for {section}.", nameof(section));
        }

        await SettleAsync(call.Services, call.Now, cancellationToken);
        var settings = (await ReadAsync(call.Db, cancellationToken)).Settings;
        if (CannotStart(call, settings, replaces: null) is { } refused)
        {
            return refused;
        }

        if (await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken, code, ConfirmNeed.SecondStep) is { } notThem)
        {
            return notThem;
        }

        settings.Pending = Waiting(call, settings, requestHost is null ? null : GateSettings.NormalizeHostName(requestHost), checksConnection, Settled(settings));
        settings.Pending.Detail = detail;
        settings.Pending.Sections = [new SectionBefore { Section = section, Json = await JsonAsync(call.Db, section, cancellationToken) }];
        AdminAudit.Add(call, action, $"{detail}; undone in 2 minutes unless confirmed");
        var store = call.Services.GetRequiredService<SettingsStore>();
        await store.SaveAsync(section, value, cancellationToken);
        await store.SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return null;
    }

    /// <summary>
    /// A request, before anyone is signed in. The first page asked for at the new address, arriving as it should, shows that
    /// the change works and gives the Admin time to sign in there. Anyone can cause that, so it happens once per change
    /// and never goes past <see cref="AddressSettings.ConfirmWithinOnceReached"/> from the save.
    /// </summary>
    public async Task ArrivedAsync(HttpContext http)
    {
        if (_pending is not { Change: { Extended: false, ChecksConnection: true } change } || change.Id == _undone ||
            !HttpMethods.IsGet(http.Request.Method) || !http.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
            !AddressEndpoints.Reached(http, options, change) || AddressEndpoints.SectionProblem(http, tried, change) is not null)
        {
            return;
        }

        var before = Volatile.Read(ref _extending);
        if (before == change.Id || Interlocked.CompareExchange(ref _extending, change.Id, before) != before)
        {
            return;
        }

        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                await AdminWrite.RunUpkeepAsync(db, async () =>
                {
                    var (settings, _, state) = await ReadAsync(db, CancellationToken.None);
                    if (state == AddressRowState.Readable && settings.Pending is { Extended: false } pending && pending.Id == change.Id && pending.Id != _undone && !Expired(pending))
                    {
                        pending.Extended = true;
                        pending.Until += AddressSettings.ConfirmWithinOnceReached - AddressSettings.ConfirmWithin;
                        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, CancellationToken.None);
                    }

                    return null;
                }, CancellationToken.None);
            }

            await RefreshAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The page still opens; the next one tries again.
            Volatile.Write(ref _extending, null);
            LogFailed(logger, exception);
        }
    }

    /// <summary>What <see cref="SaveAsync"/> would say about the values, without saving anything.</summary>
    public async Task<AddressCheck> CheckAsync(IServiceProvider services, AddressEdit edit, string? requestHost, string? clientAddress, CancellationToken cancellationToken)
    {
        var settings = (await ReadAsync(services.GetRequiredService<HomePortDb>(), cancellationToken)).Settings;
        return edit.Replaces is not null && settings.Pending?.Id == edit.Replaces
            ? await AddressRules.CheckAsync(services, options, Merge(settings.Settled, edit), requestHost, clientAddress, Settled(settings), cancellationToken)
            : await AddressRules.CheckAsync(services, options, Merge(settings.Saved, edit), requestHost, clientAddress, Saved(settings), cancellationToken);
    }

    /// <summary>The values without a change that's waiting.</summary>
    internal AddressSnapshot Settled(AddressSettings settings) => AddressSnapshot.From(options.Compose, new AddressSettings { Saved = settings.Settled }).Snapshot;

    private AddressSnapshot Saved(AddressSettings settings) => AddressSnapshot.From(options.Compose, settings).Snapshot;

    /// <summary>
    /// Keeps the waiting change <paramref name="id"/>, in the caller's transaction. A person decides this, never a token, and
    /// confirms it's them when a token started it: nobody did that yet then.
    /// </summary>
    public async Task<AdminError?> ConfirmAsync(AdminCall call, string? id, CancellationToken cancellationToken)
    {
        if (Refused(call) is { } refused)
        {
            return refused;
        }

        var (settings, _, state) = await ReadAsync(call.Db, cancellationToken);
        if (call.IsToken || settings.Pending is not { } pending || pending.Id != id || pending.Id == _undone || Expired(pending))
        {
            return new AdminError(StatusCodes.Status409Conflict, "That change was already undone.", Code: "address.expired");
        }

        if (state != AddressRowState.Readable)
        {
            return CantKeep;
        }

        if (pending.TokenId is not null && await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken, need: ConfirmNeed.SecondStep) is { } notThem)
        {
            return notThem;
        }

        NoteFormerHttp(settings, pending.OldPublicUrl, PublicUrlOf(options, settings), call.Now);
        (settings.Pending, settings.Kept) = (null, [.. settings.Kept.Prepend(pending.Id).Take(AddressSettings.MaxKept)]);
        AdminAudit.Add(call, ConfirmAction, "The new address settings are kept");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return null;
    }

    // After a move from http to https, what was issued at the old address until now has had its time (SessionCookie.PlainCounts).
    private static void NoteFormerHttp(AddressSettings settings, string? before, string? after, DateTime now)
    {
        if (AddressSnapshot.IsHttps(after) && Uri.TryCreate(before, UriKind.Absolute, out var old) && old.Scheme == Uri.UriSchemeHttp)
        {
            settings.FormerHttp = [.. settings.FormerHttp.Prepend(new FormerHttpHost(GateSettings.NormalizeHostName(old.HostName()), now))
                .DistinctBy(former => former.Host, StringComparer.Ordinal).Take(AddressSettings.MaxFormerCookieDomains)];
        }
    }

    private static string? PublicUrlOf(HomePortOptions options, AddressSettings settings) => AddressSnapshot.From(options.Compose, settings).Snapshot.PublicUrl;

    /// <summary>Undoes the waiting change <paramref name="id"/> at once, in the caller's transaction.</summary>
    public static async Task<AdminError?> UndoAsync(AdminCall call, string? id, CancellationToken cancellationToken)
    {
        if (Refused(call) is { } refused)
        {
            return refused;
        }

        var settings = (await call.Services.GetRequiredService<AddressChanges>().ReadAsync(call.Db, cancellationToken)).Settings;
        if (settings.Pending is not { } pending || pending.Id != id)
        {
            return new AdminError(StatusCodes.Status409Conflict, "That change isn't waiting any more.", Code: "address.expired");
        }

        await settings.UndoAsync(call.Db, call.Now, cancellationToken);
        AdminAudit.Add(call, UndoAction, "The address settings are back to what they were");
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        return null;
    }

    /// <summary>
    /// For the <c>admin</c> command: every setting back to its Compose value, whatever is waiting. False when all were. It writes
    /// the row even then: a running HomePort can know of a change that the row doesn't show any more, and only a whole row ends it.
    /// </summary>
    public static async Task<bool> ResetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var (settings, json, state) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        var already = json is null || (state == AddressRowState.Readable && !AddressSettings.EndsNoWait(json) && settings.Pending is null && settings.Saved.IsEmpty);
        // Only the five Compose settings: former cookie domains stay, since browsers still hold cookies there.
        await settings.UndoAsync(call.Db, call.Now, cancellationToken);
        var options = call.Services.GetRequiredService<HomePortOptions>();
        var before = PublicUrlOf(options, settings);
        settings.Saved = new AddressValues();
        NoteFormerHttp(settings, before, PublicUrlOf(options, settings), call.Now);
        await call.Services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        if (!already)
        {
            AdminAudit.Add(call, ResetAction, "Address and network settings back to the Compose values");
            await call.Db.SaveChangesAsync(cancellationToken);
        }

        return !already;
    }

    /// <summary>Brings the values in use in line with the saved row.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshing.WaitAsync(cancellationToken);
        try
        {
            AddressSettings settings;
            string? json;
            AddressRowState state;
            var waiting = _pending;
            List<SectionBefore> sections;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                (settings, json, state) = await AddressSettings.ReadAsync(db, cancellationToken, waiting?.Known);
                sections = await SectionsAsync(db, cancellationToken);
            }

            // Only what still holds what the change wrote. Where another change took over from there, it goes back to before both.
            var covered = settings.Pending?.Sections ?? [];
            _left = [.. Left(settings).Where(left => (covered.Find(before => before.Section == left.Before.Section) ?? sections.Find(now => now.Section == left.Before.Section))?.Json == left.Wrote)];
            foreach (var before in covered)
            {
                before.Json = _left.Find(left => left.Before.Section == before.Section) is { Before: { } first } ? first.Json : before.Json;
            }

            sections = [.. sections.Select(now => covered.Exists(before => before.Section == now.Section) ? now : _left.Find(left => left.Before.Section == now.Section).Before ?? now)];

            await ApplySectionsAsync(settings.Pending is { } change && (change.Id == _undone || Expired(change))
                ? [.. change.Sections, .. sections.Where(section => !change.Sections.Exists(before => before.Section == section.Section))]
                : sections);
            SeeTokenTrial(settings.TokenTrialEnded);
            if (_loaded && json == _appliedJson && (settings.Pending is not null || _pending is null))
            {
                // The row of another section can have changed by itself, and then that isn't put back any more.
                if (settings.Pending is { } same && waiting?.Change.Id == same.Id && ReferenceEquals(_pending, waiting))
                {
                    Wait(waiting with { Change = same });
                }

                await ReloadGateAsync();
                return;
            }

            if (state == AddressRowState.DamagedWhileWaiting)
            {
                LogKept(logger);
            }
            else if (state == AddressRowState.Damaged)
            {
                LogUnreadable(logger);
            }

            if (settings.Pending is { } pending)
            {
                var seen = waiting?.Change.Id == pending.Id ? waiting : null;
                var known = state == AddressRowState.DamagedWhileWaiting ? waiting!.Known
                    : new KnownTrial(json!, sections.Where(now => pending.Sections.Exists(before => before.Section == now.Section))
                        .ToDictionary(now => now.Section, now => seen?.Known.Tried.TryGetValue(now.Section, out var wrote) == true ? wrote : now.Json, StringComparer.Ordinal));
                if (pending.Id == _undone || Expired(pending))
                {
                    // Not brought back while the database still has it; TickAsync writes the undo.
                    _undone = pending.Id;
                    Wait(new WaitingChange(pending, time.GetTimestamp(), known));
                    settings.Undo();
                }
                else
                {
                    Wait(new WaitingChange(pending, seen?.Seen ?? time.GetTimestamp(), known));
                }
            }
            else
            {
                Wait(null);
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
            await UndoExpiredAsync(waiting, cancellationToken);
        }
        else if (read || _pending is not null)
        {
            await RefreshAsync(cancellationToken);
        }

        if (_left.Count > 0)
        {
            await PutBackLeftAsync(cancellationToken);
        }
    }

    private async Task PutBackLeftAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await AdminWrite.RunUpkeepAsync(db, async () =>
            {
                await SettleAsync(scope.ServiceProvider, time.GetUtcNow().UtcDateTime, cancellationToken);
                return null;
            }, cancellationToken);
        }

        await RefreshAsync(cancellationToken);
    }

    /// <summary>
    /// What a change that's over left behind in other sections, going by <paramref name="settings"/>, the address row as it is now:
    /// it ended without being kept, and nobody put these back as far as this process knows.
    /// </summary>
    private IEnumerable<(SectionBefore Before, string? Wrote)> Left(AddressSettings settings)
    {
        var left = _left;
        if (_pending is { } waiting && settings.Pending?.Id != waiting.Change.Id)
        {
            // Kept, it decides for the sections it covered, whatever an earlier one left there.
            left = settings.Kept.Contains(waiting.Change.Id) ? [.. left.Where(one => !waiting.Change.Sections.Exists(before => before.Section == one.Before.Section))]
                : [.. left, .. waiting.Change.Sections.Where(before => waiting.Known.Tried.ContainsKey(before.Section)).Select(before => (before, waiting.Known.Tried[before.Section]))];
        }

        return left.Where(one => one.Before.Json != one.Wrote);
    }

    /// <summary>
    /// Puts back what a change that nobody kept left behind (<see cref="Left"/>), in the caller's transaction and before anything
    /// else is read there. So one that starts now, before HomePort's next look, doesn't take it for what was there all along.
    /// </summary>
    internal async Task SettleAsync(IServiceProvider services, DateTime now, CancellationToken cancellationToken)
    {
        if (_pending is null && _left.Count == 0)
        {
            return;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var (settings, _, state) = await ReadAsync(db, cancellationToken);
        var (back, under) = (false, false);
        foreach (var (before, wrote) in Left(settings).ToList())
        {
            if (settings.Pending?.Sections.Find(one => one.Section == before.Section) is { } covered)
            {
                // The change that waits goes back to before both.
                if (covered.Json == wrote && state == AddressRowState.Readable)
                {
                    (covered.Json, under) = (before.Json, true);
                }
            }
            else if (await JsonAsync(db, before.Section, cancellationToken) == wrote)
            {
                await AddressSettings.PutBackAsync(db, before, now, cancellationToken);
                back = true;
            }
        }

        if (under)
        {
            await services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
        }

        if (back)
        {
            db.AuditLog.Add(new AuditEntry { Time = now, Action = UndoAction, Detail = "Nobody kept the settings that were being tried, so they were undone" });
            await db.SaveChangesAsync(cancellationToken);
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
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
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
    private async Task UndoExpiredAsync(WaitingChange waiting, CancellationToken cancellationToken)
    {
        var pending = waiting.Change;
        if (_undone != pending.Id)
        {
            // What the rows say now decides, and what was read last only when they can't be read.
            var sections = pending.Sections;
            if (await LookAsync(waiting.Known, cancellationToken) is { } look)
            {
                if (look.Change?.Id != pending.Id)
                {
                    // Kept or undone already, by the admin command for example.
                    await RefreshAsync(cancellationToken);
                    return;
                }

                sections = [.. look.Change.Sections, .. look.Sections.Where(section => !look.Change.Sections.Exists(before => before.Section == section.Section))];
            }

            _undone = pending.Id;
            await _refreshing.WaitAsync(cancellationToken);
            try
            {
                await ApplySectionsAsync(sections);
                await ApplyAsync(new AddressSettings { Saved = pending.Previous, FormerCookieDomains = [.. options.Address.FormerCookieDomains], FormerHttp = [.. options.Address.FormerHttp] });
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

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await UndoExpiredAsync(scope.ServiceProvider, pending.Id, time.GetUtcNow().UtcDateTime, cancellationToken, waiting.Known);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // It can't be written, but perhaps read: by now a row may say something else than when it was undone in memory.
            await TryRefreshAsync(cancellationToken);
            throw;
        }

        // Also puts a confirmation back that won the race for the row.
        await RefreshAsync(cancellationToken);
    }

    private async Task TryRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, exception);
        }
    }

    /// <summary>What the rows say now: the change that waits, if one still does, and the other sections. Null when they can't be read, or not soon.</summary>
    private async Task<(PendingAddress? Change, List<SectionBefore> Sections)?> LookAsync(KnownTrial known, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(ReadAsync, cancellationToken).WaitAsync(LookFor, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }

        async Task<(PendingAddress?, List<SectionBefore>)> ReadAsync()
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var settings = (await AddressSettings.ReadAsync(db, cancellationToken, known)).Settings;
            return (settings.Pending, await SectionsAsync(db, cancellationToken));
        }
    }

    private async Task<List<SectionBefore>> SectionsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var sections = new List<SectionBefore>();
        foreach (var setting in tried)
        {
            sections.Add(new SectionBefore { Section = setting.Section, Json = await JsonAsync(db, setting.Section, cancellationToken) });
        }

        return sections;
    }

    /// <summary>Writes down that the change <paramref name="id"/> ran out of time, unless it's gone already.</summary>
    /// <param name="known">The change as it was last read, to go by when it can't be any more.</param>
    internal static async Task UndoExpiredAsync(IServiceProvider services, string id, DateTime now, CancellationToken cancellationToken, KnownTrial? known = null)
    {
        var db = services.GetRequiredService<HomePortDb>();
        await AdminWrite.RunUpkeepAsync(db, async () =>
        {
            var (settings, _, state) = await AddressSettings.ReadAsync(db, cancellationToken, known);
            if (settings.Pending?.Id == id)
            {
                await settings.UndoAsync(db, now, cancellationToken);
                db.AuditLog.Add(new AuditEntry { Time = now, Action = UndoAction, Detail = "Nobody confirmed the new address settings in time, so they were undone" +
                    (state == AddressRowState.DamagedWhileWaiting ? "; the saved ones couldn't be read any more, so HomePort put back what it last read" : string.Empty) });
                await services.GetRequiredService<SettingsStore>().SaveAsync(AddressSettings.Section, settings, cancellationToken);
            }

            return null;
        }, cancellationToken);
    }

    private async Task ApplySectionsAsync(IEnumerable<SectionBefore> sections)
    {
        foreach (var section in sections)
        {
            if (tried.FirstOrDefault(setting => setting.Section == section.Section) is not { } setting ||
                (_sections.TryGetValue(section.Section, out var applied) && applied == section.Json))
            {
                continue;
            }

            try
            {
                await setting.ApplyAsync(section.Json, CancellationToken.None);
                _sections[section.Section] = section.Json;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // It must not stop the rest of an undo; tried again at the next look.
                _sections.Remove(section.Section);
                LogSection(logger, section.Section, exception);
            }
        }
    }

    private static Task<string?> JsonAsync(HomePortDb db, string section, CancellationToken cancellationToken) =>
        db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The code of a change that can't be kept, since what it belongs to can't be read.</summary>
    internal const string UnreadableCode = "settings.unreadable";

    private static readonly AdminError CantKeep = new(StatusCodes.Status409Conflict,
        "The saved address settings can't be read any more, so this change can't be kept. Undo it, or wait until it's undone, and make it again.", Code: UnreadableCode);

    internal static readonly AdminError PageOnly = new(StatusCodes.Status403Forbidden, "Change this on its admin page, where you confirm it's you.", Code: "address.page-only");

    // A step of a plan: being made, shown or applied. Whoever approves it confirms it's them and accepts the warnings.
    private static bool IsPlanned(AdminCall call) => call.HighRiskNotes is not null;

    private static AdminError? CannotStart(AdminCall call, AddressSettings settings, string? replaces) =>
        Refused(call) is { } refused ? refused
        : !call.IsToken && call.Via.Kind != AdminVia.Ui && !IsPlanned(call) ? PageOnly
        : settings.Pending is { TokenId: not null } trying && call.Via.Kind == AdminVia.Ui
            ? trying.Id == replaces ? null
                : new AdminError(StatusCodes.Status409Conflict,
                    $"API token '{trying.TokenName}' is trying other address settings now. Look at them on Address and network: you can undo them there, or save your own instead.", Code: "address.pending")
        : settings.Pending is not null
            ? new AdminError(StatusCodes.Status409Conflict, "Another change is waiting to be confirmed. Confirm or undo it first.", Code: "address.pending")
        : null;

    private static PendingAddress Waiting(AdminCall call, AddressSettings settings, string? requestHost, bool checksConnection, AddressSnapshot now, string? alsoHost = null)
    {
        return new PendingAddress
        {
            Id = Guid.NewGuid().ToString("N"),
            Until = call.Now + AddressSettings.ConfirmWithin,
            By = call.Caller.Username,
            TokenId = call.Via.TokenId,
            TokenName = call.Via.TokenName,
            PlanId = call.Via.PlanId,
            Previous = settings.Saved,
            OldHosts = [.. new[] { now.PortalHost ?? requestHost, alsoHost }.Concat(now.AdditionalHosts.Select(UnknownHosts.OwnName)).OfType<string>().Distinct()],
            OldPublicUrl = now.PublicUrl,
            ChecksConnection = checksConnection,
        };
    }

    private EndedTrial? SeeTokenTrial(DateTime? ended) =>
        _tokenTrial = ended is not { } when ? null : _tokenTrial is { } seen && seen.Ended == when ? seen : new EndedTrial(when, time.GetTimestamp());

    // By the clock, and never longer than the pause from when it was seen: a clock that was set back would stretch it.
    private TimeSpan PauseLeft(DateTime ended, DateTime now)
    {
        var (byClock, bySeen) = (ended + AddressSettings.TokenPause - now, AddressSettings.TokenPause - time.GetElapsedTime(SeeTokenTrial(ended)!.Seen));
        return byClock < bySeen ? byClock : bySeen;
    }

    private bool Expired(PendingAddress pending) =>
        time.GetUtcNow().UtcDateTime >= pending.Until ||
        (_pending is { } seen && seen.Change.Id == pending.Id && time.GetElapsedTime(seen.Seen) >= (seen.Change.Extended ? AddressSettings.ConfirmWithinOnceReached : AddressSettings.ConfirmWithin));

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
        _gateOwed |= Differences(before, snapshot).Count > 0;
        await ReloadGateAsync();
    }

    // Until it works: an undo has to reach the gate too, also when the database couldn't be read at that moment.
    private async Task ReloadGateAsync()
    {
        if (!_gateOwed)
        {
            return;
        }

        try
        {
            await gate.ReloadAsync(CancellationToken.None);
            _gateOwed = false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogGate(logger, exception);
        }
    }

    private static AdminError? Refused(AdminCall call) =>
        call.Caller.GroupId != GroupLevels.Admin ? new AdminError(StatusCodes.Status403Forbidden, "Only Admins change HomePort's address and network settings.")
        : call.MayChange(ItemOwner.HomePort) ?? (call.IsToken && !IsPlanned(call) && !call.Allows(AdminApi.AgentScopes.AddressWrite)
            ? new AdminError(StatusCodes.Status403Forbidden, "This token doesn't have the address:write scope.", Code: "auth.scope")
            : call.HighRisk("HomePort's address and network settings", "This needs a token with admin:high."));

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

    internal static bool Same(AddressValues a, AddressValues b) =>
        a.PublicUrl == b.PublicUrl && a.CookieDomain == b.CookieDomain && Same(a.TrustedProxyNetworks, b.TrustedProxyNetworks) &&
        Same(a.FrameAncestors, b.FrameAncestors) && Same(a.AdditionalHosts, b.AdditionalHosts);

    private static bool Same(List<string>? a, List<string>? b) => a is null || b is null ? a is null && b is null : a.SequenceEqual(b);

    /// <summary>The settings saved in an archive that this install doesn't have, in words, or null.</summary>
    internal static string? NotRestored(AddressValues archive, AddressValues live)
    {
        var values = new List<string>();
        Add("public address", archive.PublicUrl, live.PublicUrl);
        Add("trusted proxies", Text(archive.TrustedProxyNetworks), Text(live.TrustedProxyNetworks));
        Add("sites that may show HomePort", Text(archive.FrameAncestors), Text(live.FrameAncestors));
        Add("cookie domain", archive.CookieDomain, live.CookieDomain);
        Add("additional names", Text(archive.AdditionalHosts), Text(live.AdditionalHosts));
        return values.Count == 0 ? null
            : "Address settings aren't restored, so this install keeps its own. " +
              $"The archive had: {string.Join("; ", values)}. Set what you want here on Portal settings > Address and network.";

        void Add(string what, string? archived, string? here)
        {
            if (archived is not null && archived != here)
            {
                values.Add($"{what} {(archived.Length == 0 ? "none" : archived)}");
            }
        }

        static string? Text(List<string>? list) => list is null ? null : string.Join(", ", list);
    }

    /// <summary>What the waiting change does, in words: other settings, values that differ, and values that only come from elsewhere now.</summary>
    internal static List<string> WaitingWords(HomePortOptions options, AddressSettings settings)
    {
        var (was, saved) = (settings.Settled, settings.Saved);
        var (before, after) = (From(was), From(saved));
        var words = Differences(before, after);
        Source("public address", was.PublicUrl, saved.PublicUrl, before.PublicUrl == after.PublicUrl);
        Source("trusted proxies", was.TrustedProxyNetworks, saved.TrustedProxyNetworks, before.TrustedProxyNetworks.SequenceEqual(after.TrustedProxyNetworks));
        Source("sites that may show HomePort", was.FrameAncestors, saved.FrameAncestors, before.FrameAncestors.SequenceEqual(after.FrameAncestors));
        Source("cookie domain", was.CookieDomain, saved.CookieDomain, before.CookieDomain == after.CookieDomain);
        Source("additional names", was.AdditionalHosts, saved.AdditionalHosts, before.AdditionalHosts.SequenceEqual(after.AdditionalHosts));
        if (settings.Pending?.Detail is { Length: > 0 } detail)
        {
            words.Insert(0, settings.Pending.Sections.Exists(section => section.Section == Https.HttpsSettings.Section) ? $"HomePort's own HTTPS: {detail}" : detail);
        }

        return words;

        AddressSnapshot From(AddressValues values) => AddressSnapshot.From(options.Compose, new AddressSettings { Saved = values }).Snapshot;

        void Source(string what, object? from, object? to, bool same)
        {
            if (same && from is null != to is null)
            {
                words.Add($"{what}: {SourceWords(to is not null)}");
            }
        }
    }

    /// <summary>For a value that stays the same and only comes from elsewhere.</summary>
    internal static string SourceWords(bool saved) =>
        saved ? "stays the same, and is saved in HomePort instead of coming from Compose" : "stays the same, and comes from Compose again instead of being saved in HomePort";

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

    [LoggerMessage(EventId = 210, Level = LogLevel.Warning, Message = "Some or all of the saved address settings can't be read, so the Compose values are used for those. Save them again on Admin > Address and network.")]
    private static partial void LogUnreadable(ILogger logger);

    [LoggerMessage(EventId = 216, Level = LogLevel.Warning, Message = "The saved address settings can't be read any more while a change waits. It can't be kept; HomePort goes back to what it last read when its time is up.")]
    private static partial void LogKept(ILogger logger);

    [LoggerMessage(EventId = 211, Level = LogLevel.Warning, Message = "The saved {Setting} can't be used, so its Compose value is. Save it again on Admin > Address and network.")]
    private static partial void LogUnusable(ILogger logger, string setting);

    [LoggerMessage(EventId = 212, Level = LogLevel.Warning, Message = "Nobody confirmed the new address settings in time, so they were undone.")]
    private static partial void LogUndone(ILogger logger);

    [LoggerMessage(EventId = 213, Level = LogLevel.Error, Message = "The address settings couldn't be read or saved; trying again.")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 215, Level = LogLevel.Error, Message = "The settings section {Section} couldn't be taken over; trying again.")]
    private static partial void LogSection(ILogger logger, string section, Exception exception);

    [LoggerMessage(EventId = 214, Level = LogLevel.Error, Message = "The gate couldn't take over the new address settings.")]
    private static partial void LogGate(ILogger logger, Exception exception);
}
