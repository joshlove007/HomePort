using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>How reading SHIP goes, as the admin page and the Overview show it.</summary>
internal sealed record ShipSyncStatus
{
    /// <summary>The last complete answer, or null when there was none since HomePort started.</summary>
    public DateTimeOffset? LastGood { get; init; }

    /// <summary>When reading first failed after it last worked; null while it works.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    public ShipFeedFailure? Failure { get; init; }

    /// <summary>What to fix, in words for the page. Null while it works.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Keeps HomePort's copy of SHIP up to date while HomePort follows it: once a minute what changed, and everybody at the
/// start, once a day and when SHIP asks for it. One read at a time, shared by everybody who's waiting for one. While SHIP
/// can't be read, the last good copy stays. Then the accounts follow (<see cref="ShipFollower"/>). Off, it reads nothing.
/// </summary>
internal sealed partial class ShipSync : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SnapshotEvery = TimeSpan.FromDays(1);
    public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(15);

    public const string FailedAction = "oidc.ship-read-failed";
    public const string WorksAction = "oidc.ship-read-works";
    public const string FrozenAction = "oidc.ship-frozen";

    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CursorEvery = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<ShipSync> _logger;
    private readonly CancellationTokenSource _stop;

    // For the read under way and for what the last one left behind.
    private readonly Lock _gate = new();
    private Reading? _reading;

    // Waits are measured, not read off the clock: somebody may set that back.
    private long? _next;
    private long? _notBefore;
    private long? _lastGood;
    private long? _failingSince;
    private int _failures;

    // Where everybody was read from since the start. Another connection has to say who it has before its changes count.
    private (string Provider, string Connection)? _everybodyFrom;
    private bool _alerted;

    // Where SHIP's next changes start, as long as the saved cursor is still the one it came after.
    private (string? Saved, string Now)? _cursor;

    public ShipSync(IServiceScopeFactory scopes, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<ShipSync> logger)
    {
        (_scopes, _time, _logger) = (scopes, time, logger);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
    }

    public ShipSyncStatus Status { get; private set; } = new();

    /// <summary>After every read that worked, whoever asked for it.</summary>
    public event Action? Worked;

    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<ShipSync>();
        services.AddSingleton<ShipRoles>();
        services.AddSingleton<Oidc.ShipClaimValues>();
        services.AddHostedService<ShipSyncWorker>();
    }

    /// <summary>Whether the next read is due: a minute after one that worked, later after one that didn't.</summary>
    public bool IsDue => IsPast(_next);

    /// <summary>
    /// Reads SHIP now, unless the last good read is younger than <paramref name="freshFor"/>. True when the copy is up to
    /// date afterwards, false when SHIP couldn't be read (<see cref="Status"/> says why) or HomePort doesn't follow it.
    /// Whoever asks while a read is under way gets its result. <paramref name="cancellationToken"/> only ends the waiting.
    /// While SHIP can't be read, only <see cref="TimeSpan.Zero"/> (somebody asked for it) tries again before it's due.
    /// </summary>
    public async Task<bool> ReadAsync(TimeSpan freshFor, CancellationToken cancellationToken)
    {
        var asked = _time.GetTimestamp();
        while (true)
        {
            var on = await IsOnAsync(cancellationToken);
            Reading reading;
            lock (_gate)
            {
                if (!on)
                {
                    if (_reading is null)
                    {
                        Forget();
                    }

                    return false;
                }

                if (_reading is null)
                {
                    if (Status.Failure is null && _lastGood is { } last && _time.GetElapsedTime(last) < freshFor)
                    {
                        return true;
                    }

                    if (!IsPast(_notBefore) || (Status.Failure is not null && freshFor > TimeSpan.Zero && !IsDue))
                    {
                        return false;
                    }

                    _reading = Start();
                }

                reading = _reading;
            }

            if (!await reading.Task.WaitAsync(cancellationToken))
            {
                return false;
            }

            // One that was already under way can have missed what somebody who asks for "now" wants to see.
            if (freshFor > TimeSpan.Zero || reading.Started >= asked)
            {
                return true;
            }
        }
    }

    private sealed record Reading(long Started, Task<bool> Task);

    // Belongs to nobody who asked for it: when one of them goes away, the others still wait.
    private Reading Start()
    {
        using (ExecutionContext.SuppressFlow())
        {
            return new Reading(_time.GetTimestamp(), Task.Run(RunAsync));
        }
    }

    private async Task<bool> RunAsync()
    {
        var stopping = _stop.Token;
        var due = IsDue;
        try
        {
            switch (await ReadAndStoreAsync(stopping))
            {
                case Stored.Yes:
                    // Apart from storing: the copy is complete and checked by now, and what follows from it has its own limits.
                    await ShipFollower.FollowAsync(_scopes, _time, stopping);
                    await WorkedAsync(stopping);
                    return true;
                case Stored.Off:
                    Forget();
                    return false;
                default:
                    // Somebody turned it off and on meanwhile, or SHIP has another address by now. The next look reads again.
                    _next = null;
                    return false;
            }
        }
        catch (ShipFeedException exception)
        {
            await FailedAsync(exception, due, stopping);
            return false;
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            LogNotStored(_logger, exception);
            await FailedAsync(new ShipFeedException(ShipFeedFailure.NotStored, "HomePort read SHIP but couldn't save what it got, or couldn't bring its accounts up to date. It tries again by itself. HomePort's log says more."), due, stopping);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _reading = null;
            }
        }
    }

    private async Task<bool> IsOnAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On;
    }

    private async Task<Stored> ReadAndStoreAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var (target, missing) = await ShipFeedTarget.FindAsync(services, cancellationToken);
        if (target is null)
        {
            throw new ShipFeedException(ShipFeedFailure.ClientRefused, missing!);
        }

        try
        {
            return await ReadAndStoreAsync(services, db, target, cancellationToken);
        }
        catch (ShipFeedException)
        {
            // Nor does it count that the old address had trouble.
            if (await target.IsStillAsync(db, cancellationToken))
            {
                throw;
            }

            return Stored.Moved;
        }
    }

    private async Task<Stored> ReadAndStoreAsync(IServiceProvider services, HomePortDb db, ShipFeedTarget target, CancellationToken cancellationToken)
    {
        var state = await services.GetRequiredService<SettingsStore>().GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var feed = services.GetRequiredService<ShipFeed>();
        var cursor = _cursor is { } known && known.Saved == state.Cursor ? known.Now : state.Cursor;
        // One from the future: the clock was set back since.
        var from = (target.ProviderId, target.Connection);
        if (_everybodyFrom == from && cursor is not null && state.Issuer == target.Issuer && state.SnapshotAt is { } full && Now - full < SnapshotEvery && full <= Now &&
            !await ShipCopy.NeedsSnapshotAsync(db, cancellationToken))
        {
            try
            {
                var changes = await feed.ReadChangesAsync(target, cursor, cancellationToken);
                if (await ShipCopy.CompareAsync(db, changes, Now, cancellationToken) is { } change)
                {
                    return await StoreAsync(target, state, changes.Cursor, null, change, cancellationToken);
                }
            }
            catch (ShipFeedException exception) when (exception.Failure is ShipFeedFailure.Resync or ShipFeedFailure.BadAnswer)
            {
                // SHIP can't go on from there, or its answer is no use, and asking for the same again wouldn't help.
                // Below, everybody is read again.
            }
        }

        var snapshot = await feed.ReadSnapshotAsync(target, cancellationToken);
        if (!snapshot.HasTotals)
        {
            throw new ShipFeedException(ShipFeedFailure.TooOld,
                "This SHIP is too old for HomePort to follow. It can leave people out without saying so. Update SHIP. Until then nobody's access changes.");
        }

        var stored = await StoreAsync(target, state, snapshot.Cursor!, Now, await ShipCopy.CompareAsync(db, snapshot, Now, cancellationToken), cancellationToken);
        if (stored == Stored.Yes)
        {
            _everybodyFrom = from;
        }

        return stored;
    }

    private enum Stored
    {
        Yes,

        /// <summary>HomePort doesn't follow SHIP any more: the copy is gone, and mustn't come back.</summary>
        Off,

        /// <summary>The copy isn't the one the answer was compared with, or SHIP is no longer at the address that gave it.</summary>
        Moved,
    }

    // The copy, its cursor and the groups inside each level's group in one write. Only then does the cursor move on.
    private async Task<Stored> StoreAsync(ShipFeedTarget target, ShipDirectoryState before, string cursor, DateTime? snapshotAt, ShipCopyChange change, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (!change.Any && snapshotAt is null && before.CursorAt is { } saved && Now - saved < CursorEvery && saved <= Now)
        {
            if (!await target.IsStillAsync(db, cancellationToken))
            {
                return Stored.Moved;
            }

            _cursor = (before.Cursor, cursor);
            return Stored.Yes;
        }

        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var stored = Stored.Moved;
        await AdminWrite.RunAsync(db, async () =>
        {
            var links = await settings.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
            var state = await settings.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
            if (!links.On || (state.Issuer, state.Cursor, state.SnapshotAt) != (before.Issuer, before.Cursor, before.SnapshotAt) || !await target.IsStillAsync(db, cancellationToken))
            {
                stored = links.On ? Stored.Moved : Stored.Off;
                return AdminError.NotAuthorized;
            }

            await ShipCopy.WriteAsync(db, change, cancellationToken);
            if (change.Groups is { } groups)
            {
                if (ShipCopy.RememberNested(links, groups))
                {
                    await settings.SaveAsync(ShipDirectorySettings.Section, links, cancellationToken);
                }

                await ShipCopy.ForgetGroupsAsync(db, links, groups, cancellationToken);
                await NoteFrozenAsync(db, links, groups, state, cancellationToken);
            }

            (state.Issuer, state.Cursor, state.CursorAt, state.SnapshotAt) = (target.Issuer, cursor, Now, snapshotAt ?? state.SnapshotAt);
            await settings.SaveAsync(ShipDirectoryState.Section, state, cancellationToken);
            stored = Stored.Yes;
            return null;
        }, cancellationToken);
        if (stored == Stored.Yes)
        {
            _cursor = (cursor, cursor);
        }

        return stored;
    }

    // One entry, and so one alert, when a level stops following SHIP for some people, or because of another group.
    private async Task NoteFrozenAsync(HomePortDb db, ShipDirectorySettings links, ShipSnapshot groups, ShipDirectoryState state, CancellationToken cancellationToken)
    {
        var frozen = new List<ShipFrozenLevel>();
        foreach (var link in links.Links)
        {
            var (level, _) = ShipPlanner.Resolve(groups, link);
            if (!level.Frozen)
            {
                continue;
            }

            List<ShipNestedGroup> missing = level.GroupMissing ? [new() { Id = link.ShipGroupId, Name = link.Name }] : [.. level.MissingInside];
            frozen.Add(new ShipFrozenLevel { GroupId = link.GroupId, Missing = [.. missing.Select(g => g.Id).Order()] });
            var known = state.Frozen.Find(f => f.GroupId == link.GroupId)?.Missing ?? [];
            if (missing.TrueForAll(g => known.Contains(g.Id)))
            {
                continue;
            }

            var name = await db.Groups.Where(g => g.Id == link.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken) ?? "?";
            var shown = string.Join(", ", missing.Take(5).Select(g => g.Name is null ? "a group without a name" : $"'{g.Name}'"));
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now,
                Action = FrozenAction,
                Detail = $"Level '{name}': SHIP no longer lists {shown}{(missing.Count > 5 ? " and more" : null)}",
            });
        }

        state.Frozen = frozen;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task WorkedAsync(CancellationToken cancellationToken)
    {
        (_failures, _next, _notBefore, _lastGood, _failingSince) = (0, After(Interval), null, _time.GetTimestamp(), null);
        Status = new ShipSyncStatus { LastGood = _time.GetUtcNow() };
        if (_alerted && await AuditAsync(WorksAction, "SHIP can be read again", cancellationToken))
        {
            _alerted = false;
        }

        Worked?.Invoke();
    }

    private async Task FailedAsync(ShipFeedException exception, bool due, CancellationToken cancellationToken)
    {
        var retry = exception.RetryAfter is { } asked ? asked < LongestWait ? asked : LongestWait : TimeSpan.Zero;
        _notBefore = retry > TimeSpan.Zero ? After(retry) : null;
        // One somebody asked for in between doesn't put off the next regular one.
        if (due)
        {
            _failures++;
            // Trouble that passes by itself is tried again soon, with growing waits; a setting that's wrong isn't.
            var wait = exception.Failure switch
            {
                ShipFeedFailure.Unreachable or ShipFeedFailure.Busy or ShipFeedFailure.Resync or ShipFeedFailure.NotStored => Interval * Math.Pow(2, Math.Min(_failures - 1, 4)),
                ShipFeedFailure.GroupUnresolved => Interval,
                _ => Interval * 5,
            };
            wait = retry > wait ? retry : wait;
            _next = After(wait < LongestWait ? wait : LongestWait);
        }
        else if (_notBefore > _next)
        {
            _next = _notBefore;
        }

        var since = _failingSince ??= _time.GetTimestamp();
        Status = Status with { FailingSince = Status.FailingSince ?? _time.GetUtcNow(), Failure = exception.Failure, Problem = exception.Message };
        if (!_alerted && _time.GetElapsedTime(since) >= AlertAfter)
        {
            _alerted = await AuditAsync(FailedAction, exception.Message, cancellationToken);
        }
    }

    // False when it couldn't be written: then the next read tries again.
    private async Task<bool> AuditAsync(string action, string detail, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            db.AuditLog.Add(new AuditEntry { Time = Now, Action = action, Detail = detail });
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotStored(_logger, exception);
            return false;
        }
    }

    // Off: the next time it's on starts from scratch.
    private void Forget()
    {
        (_cursor, _everybodyFrom, _failures, _alerted, Status) = (null, null, 0, false, new());
        (_next, _notBefore, _lastGood, _failingSince) = (After(Interval), null, null, null);
    }

    private bool IsPast(long? moment) => moment is not { } at || _time.GetTimestamp() >= at;

    private long After(TimeSpan wait) => _time.GetTimestamp() + (long)(wait.TotalSeconds * _time.TimestampFrequency);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [LoggerMessage(EventId = 785, Level = LogLevel.Error, Message = "SHIP directory: couldn't save what was read")]
    private static partial void LogNotStored(ILogger logger, Exception exception);

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

/// <summary>Has <see cref="ShipSync"/> read SHIP whenever that's due.</summary>
internal sealed partial class ShipSyncWorker(ShipSync sync, TimeProvider time, ILogger<ShipSyncWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Look = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Look, time);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (sync.IsDue)
                    {
                        await sync.ReadAsync(TimeSpan.Zero, stoppingToken);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // A busy database (a restore, a long import): the next look tries again.
                    LogLookFailed(logger, exception);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [LoggerMessage(EventId = 783, Level = LogLevel.Warning, Message = "SHIP directory: couldn't bring the copy up to date")]
    private static partial void LogLookFailed(ILogger logger, Exception exception);
}
