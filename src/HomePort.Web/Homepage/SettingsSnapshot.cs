using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>
/// Reads that have to agree with each other, such as a widget's settings and its stored password, in one read
/// transaction: a save committed in between can't pair the new password with the old URL (and so send it to the old
/// address). The transaction ends before this returns, so callers talk to the app afterwards and never hold the
/// database while they wait for it.
/// </summary>
internal static class SettingsSnapshot
{
    public static async Task<T> ReadAsync<T>(HomePortDb db, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            // Already inside a transaction (an admin change): its reads agree with each other anyway.
            return await read();
        }

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            // BEGIN DEFERRED: a read-only snapshot that doesn't take the write lock, unlike AdminWrite's BEGIN IMMEDIATE.
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, cancellationToken);
            try
            {
                var result = await read();
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            finally
            {
                await db.Database.UseTransactionAsync(null, CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
