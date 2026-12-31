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
/// start, once a day and when SHIP asks for it. One read at a time. While SHIP can't be read, the last good copy stays.
/// Off, it reads nothing.
/// </summary>
internal sealed partial class ShipSync(IServiceScopeFactory scopes, TimeProvider time, ILogger<ShipSync> logger) : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SnapshotEvery = TimeSpan.FromDays(1);
    public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(15);

    public const string FailedAction = "oidc.ship-read-failed";
    public const string WorksAction = "oidc.ship-read-works";

    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CursorEvery = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _one = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private int _failures;
    private bool _readSinceStart;
    private bool _alerted;
    private string? _cursor;

    public ShipSyncStatus Status { get; private set; } = new();

    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<ShipSync>();
        services.AddHostedService<ShipSyncWorker>();
    }

    /// <summary>Whether the next read is due: a minute after one that worked, later after one that didn't.</summary>
    public bool IsDue => time.GetUtcNow() >= _next;

    /// <summary>
    /// Reads SHIP now, unless the last good read is younger than <paramref name="freshFor"/>. True when the copy is up to
    /// date afterwards, false when SHIP couldn't be read (<see cref="Status"/> says why) or HomePort doesn't follow it.
    /// </summary>
    public async Task<bool> ReadAsync(TimeSpan freshFor, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            if (!await IsOnAsync(cancellationToken))
            {
                Forget();
                return false;
            }

            if (Status is { Failure: null, LastGood: { } last } && time.GetUtcNow() - last < freshFor)
            {
                return true;
            }

            try
            {
                await ReadAndStoreAsync(cancellationToken);
                await FollowAsync(cancellationToken);
                await WorkedAsync(cancellationToken);
                return true;
            }
            catch (ShipFeedException exception)
            {
                await FailedAsync(exception, cancellationToken);
                return false;
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<bool> IsOnAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On;
    }

    private async Task ReadAndStoreAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var (target, missing) = await ShipFeedTarget.FindAsync(services, cancellationToken);
        if (target is null)
        {
            throw new ShipFeedException(ShipFeedFailure.ClientRefused, missing!);
        }

        var state = await services.GetRequiredService<SettingsStore>().GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var feed = services.GetRequiredService<ShipFeed>();
        var cursor = _cursor ?? state.Cursor;
        if (_readSinceStart && cursor is not null && state.Issuer == target.Issuer && state.SnapshotAt is { } full && Now - full < SnapshotEvery &&
            !await ShipCopy.NeedsSnapshotAsync(db, cancellationToken))
        {
            try
            {
                var changes = await feed.ReadChangesAsync(target, cursor, cancellationToken);
                if (await StoreAsync(target, changes.Cursor, changes.Items.Count > 0, null, copy => ShipCopy.StoreAsync(copy, changes, Now, cancellationToken), cancellationToken))
                {
                    return;
                }
            }
            catch (ShipFeedException exception) when (exception.Failure == ShipFeedFailure.Resync)
            {
                // SHIP can't go on from there. Below, everybody is read again.
            }
        }

        var snapshot = await feed.ReadSnapshotAsync(target, cancellationToken);
        if (!snapshot.HasTotals)
        {
            throw new ShipFeedException(ShipFeedFailure.TooOld,
                "This SHIP is too old for HomePort to follow. It can leave people out without saying so. Update SHIP. Until then nobody's access changes.");
        }

        await StoreAsync(target, snapshot.Cursor!, true, Now, async copy =>
        {
            await ShipCopy.StoreAsync(copy, snapshot, Now, cancellationToken);
            return true;
        }, cancellationToken);
        _readSinceStart = true;
    }

    // The copy, its cursor and the groups inside each level's group in one write. False when the copy couldn't take it.
    private async Task<bool> StoreAsync(ShipFeedTarget target, string cursor, bool changed, DateTime? snapshotAt, Func<HomePortDb, Task<bool>> store, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var state = await settings.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        if (!changed && state.CursorAt is { } saved && Now - saved < CursorEvery)
        {
            _cursor = cursor;
            return true;
        }

        var taken = false;
        await AdminWrite.RunAsync(db, async () =>
        {
            // Turned off meanwhile: the copy is gone, and mustn't come back.
            var links = await settings.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
            if (!links.On)
            {
                taken = true;
                return AdminError.NotAuthorized;
            }

            if (!await store(db))
            {
                return AdminError.NotAuthorized;
            }

            if (changed && await ShipCopy.RememberNestedAsync(db, links, await ShipCopy.ReadAsync(db, cancellationToken), cancellationToken))
            {
                await settings.SaveAsync(ShipDirectorySettings.Section, links, cancellationToken);
            }

            var next = await settings.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
            (next.Issuer, next.Cursor, next.CursorAt, next.SnapshotAt) = (target.Issuer, cursor, Now, snapshotAt ?? next.SnapshotAt);
            await settings.SaveAsync(ShipDirectoryState.Section, next, cancellationToken);
            taken = true;
            return null;
        }, cancellationToken);
        if (taken)
        {
            _cursor = cursor;
        }

        return taken;
    }

    // Apart from storing: the copy is complete and checked by now, and what follows from it still has to pass the limits.
    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        try
        {
            await AdminWrite.RunAsync(db, async () =>
            {
                if (!(await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On)
                {
                    return AdminError.NotAuthorized;
                }

                await ShipFollower.ApplyAsync(db, store, Now, ShipApproval.None, cancellationToken);
                return null;
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
        {
            LogNotApplied(logger, exception);
            throw new ShipFeedException(ShipFeedFailure.BadAnswer, "HomePort read SHIP but couldn't bring its accounts up to date. The log says more.");
        }
    }

    private async Task WorkedAsync(CancellationToken cancellationToken)
    {
        (_failures, _next) = (0, time.GetUtcNow() + Interval);
        Status = new ShipSyncStatus { LastGood = time.GetUtcNow() };
        if (_alerted)
        {
            _alerted = false;
            await AuditAsync(WorksAction, "SHIP can be read again", cancellationToken);
        }
    }

    private async Task FailedAsync(ShipFeedException exception, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        _failures++;
        // Trouble that passes by itself is tried again soon, with growing waits; a setting that's wrong isn't.
        var wait = exception.Failure switch
        {
            ShipFeedFailure.Unreachable or ShipFeedFailure.Busy or ShipFeedFailure.Resync => Interval * Math.Pow(2, Math.Min(_failures - 1, 4)),
            ShipFeedFailure.GroupUnresolved => Interval,
            _ => Interval * 5,
        };
        wait = exception.RetryAfter > wait ? exception.RetryAfter.Value : wait;
        _next = now + (wait < LongestWait ? wait : LongestWait);
        Status = Status with { FailingSince = Status.FailingSince ?? now, Failure = exception.Failure, Problem = exception.Message };
        if (!_alerted && now - Status.FailingSince >= AlertAfter)
        {
            _alerted = true;
            await AuditAsync(FailedAction, exception.Message, cancellationToken);
        }
    }

    private async Task AuditAsync(string action, string detail, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        db.AuditLog.Add(new AuditEntry { Time = Now, Action = action, Detail = detail });
        await db.SaveChangesAsync(cancellationToken);
    }

    // Off: the next time it's on starts from scratch.
    private void Forget()
    {
        (_cursor, _readSinceStart, _failures, _alerted, Status) = (null, false, 0, false, new());
        _next = time.GetUtcNow() + Interval;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    [LoggerMessage(EventId = 784, Level = LogLevel.Error, Message = "SHIP directory: couldn't bring the accounts up to date")]
    private static partial void LogNotApplied(ILogger logger, Exception exception);

    public void Dispose() => _one.Dispose();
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
