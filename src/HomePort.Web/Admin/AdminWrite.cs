using System.Data;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>Runs an admin change (its checks and its writes) as one database transaction.</summary>
internal static class AdminWrite
{
    /// <summary>Instead of changing a bit of settings that can't be read (<see cref="SettingsStore.SaveAsync"/>).</summary>
    public static AdminError Damaged { get; } = new(StatusCodes.Status409Conflict,
        "Not saved: the settings this belongs to can't be read right now. An Admin has to repair them first: open their own page, check everything and save it, or restore a backup.",
        Code: "settings.unreadable");

    /// <summary>
    /// <see cref="RunAsync(HomePortDb, Func{Task{AdminError}}, CancellationToken)"/> for a change a trusted token may
    /// make: its "apply without approval" is checked again under the write lock.
    /// </summary>
    public static Task<AdminError?> RunAsync(AdminCall call, Func<Task<AdminError?>> change, CancellationToken cancellationToken) =>
        RunAsync(call.Db, async () =>
        {
            RepairWatch.NoteCaller(call.Db, call.Caller, call.Now, call.Via.Stamp);
            return await ApiTokens.ApiTokenTrust.CheckStillOnAsync(call, cancellationToken) ?? await change();
        }, cancellationToken);

    /// <summary>
    /// Runs <paramref name="change"/> in a transaction and commits it only when it returns no error. Serializable makes
    /// SQLite start with <c>BEGIN IMMEDIATE</c>, which takes the write lock before the first read, so the checks inside
    /// (one default, the last admin) see exactly the data the change is saved against: a second writer waits for this
    /// one instead of acting on a stale read. Whoever sent the request is checked again there too (<see cref="SaveCheck"/>),
    /// so one that lost its rights meanwhile, or waited for the lock, changes nothing. An
    /// admin API request with an idempotency key has its key marked in the same commit (<see cref="AdminApi.Idempotency.NoteChangeAsync"/>).
    /// </summary>
    public static Task<AdminError?> RunAsync(HomePortDb db, Func<Task<AdminError?>> change, CancellationToken cancellationToken) =>
        RunAsync(db, async () => await SaveCheck.RefusalAsync(db, cancellationToken) ?? await change(), upkeep: false, cancellationToken);

    /// <summary>
    /// The same for what HomePort writes down for itself, which may happen to be during somebody's request: a renewed
    /// token, or what a server answered. Nobody asked for it, so it doesn't depend on who is there.
    /// </summary>
    public static Task<AdminError?> RunUpkeepAsync(HomePortDb db, Func<Task<AdminError?>> change, CancellationToken cancellationToken) =>
        RunAsync(db, change, upkeep: true, cancellationToken);

    private static async Task<AdminError?> RunAsync(HomePortDb db, Func<Task<AdminError?>> change, bool upkeep, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        // What HomePort writes down for itself has nobody to ask, and repairs nothing somebody set.
        using var watch = upkeep ? null : new RepairWatch(db);
        AdminError? error;
        try
        {
            error = await change();
            if (error is null && watch is not null)
            {
                await watch.SettleAsync(cancellationToken);
            }
        }
        catch (DamagedSettingsException) when (!upkeep)
        {
            return Damaged;
        }

        if (error is null)
        {
            if (!upkeep)
            {
                await AdminApi.Idempotency.NoteChangeAsync(db, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return error;
    }
}
